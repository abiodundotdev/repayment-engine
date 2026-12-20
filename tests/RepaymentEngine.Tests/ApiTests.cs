using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.EntityFrameworkCore;
using RepaymentEngine.Api.Endpoints;
using RepaymentEngine.Api.Infrastructure;
using RepaymentEngine.Domain;

namespace RepaymentEngine.Tests;

public sealed record SentEvent(string Topic, string Key, string Payload, string Type, IReadOnlyDictionary<string, string>? Headers);

public sealed class FakeProducer : IEventProducer
{
    public System.Collections.Concurrent.ConcurrentQueue<SentEvent> Sent { get; } = new();
    public Task ProduceAsync(string topic, string key, string payload, Guid eventId, string eventType, CancellationToken ct,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        Sent.Enqueue(new(topic, key, payload, eventType, extraHeaders));
        return Task.CompletedTask;
    }
}

public sealed class ServicingApiFactory : WebApplicationFactory<Program>
{
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 1, 15, 8, 0, 0, TimeSpan.Zero));
    public FakeProducer Producer { get; } = new();
    private readonly string _db = Path.Combine(Path.GetTempPath(), $"servicing-{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("Database:Provider", "Sqlite");
        builder.UseSetting("ConnectionStrings:Servicing", $"Data Source={_db}");
        builder.UseSetting("Jobs:LateFees", "false");
        builder.UseSetting("Outbox:Enabled", "false");
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(Clock);
            s.RemoveAll<IEventProducer>(); s.AddSingleton<IEventProducer>(Producer);
        });
    }
}

public class ApiTests(ServicingApiFactory factory) : IClassFixture<ServicingApiFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly HttpClient _http = factory.CreateClient();

    private async Task<LoanView> Disburse()
    {
        var res = await _http.PostAsJsonAsync("/loans", new DisburseRequest("b-9", 60_000m, 0.24m, 6, new DateOnly(2026, 1, 15), InterestMethod.ReducingBalance, "NGN"), Json);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<LoanView>(Json))!;
    }

    [Fact]
    public async Task Payments_are_allocated_stored_and_idempotent()
    {
        var loan = await Disburse();
        Assert.Equal(6, loan.Schedule.Count);
        var pay = new PaymentRequest("pay-1", loan.Schedule[0].Outstanding, new DateOnly(2026, 2, 15));
        var first = (await (await _http.PostAsJsonAsync($"/loans/{loan.Id}/payments", pay, Json)).Content.ReadFromJsonAsync<PaymentResponse>(Json))!;
        Assert.False(first.Duplicate);
        Assert.Equal(1_200m, first.Interest);

        var again = (await (await _http.PostAsJsonAsync($"/loans/{loan.Id}/payments", pay, Json)).Content.ReadFromJsonAsync<PaymentResponse>(Json))!;
        Assert.True(again.Duplicate);

        var view = (await _http.GetFromJsonAsync<LoanView>($"/loans/{loan.Id}", Json))!;
        Assert.True(view.Schedule[0].Paid);
        Assert.False(view.Schedule[1].Paid);
    }

    [Fact]
    public async Task Late_fee_job_marks_arrears_and_is_safe_to_rerun()
    {
        var loan = await Disburse();
        var r1 = await (await _http.PostAsync("/jobs/late-fees?asOf=2026-02-25", null)).Content.ReadFromJsonAsync<Dictionary<string, int>>();
        Assert.True(r1!["charged"] >= 1);
        var r2 = await (await _http.PostAsync("/jobs/late-fees?asOf=2026-02-25", null)).Content.ReadFromJsonAsync<Dictionary<string, int>>();
        Assert.Equal(0, r2!["charged"]);

        factory.Clock.SetUtcNow(new DateTimeOffset(2026, 2, 25, 8, 0, 0, TimeSpan.Zero));
        var view = (await _http.GetFromJsonAsync<LoanView>($"/loans/{loan.Id}", Json))!;
        Assert.Equal("InArrears", view.Status);
        Assert.Equal(10, view.DaysPastDue);
    }

    [Fact]
    public async Task Quote_then_settle_closes_the_loan_and_short_settlement_is_rejected()
    {
        var loan = await Disburse();
        var quote = await _http.GetFromJsonAsync<Dictionary<string, JsonElement>>($"/loans/{loan.Id}/payoff-quote?asOf=2026-01-30");
        var total = quote!["total"].GetDecimal();

        var short_ = await _http.PostAsJsonAsync($"/loans/{loan.Id}/settlement", new PaymentRequest("s-0", total - 1m, new DateOnly(2026, 1, 30)), Json);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, short_.StatusCode);

        var ok = (await (await _http.PostAsJsonAsync($"/loans/{loan.Id}/settlement", new PaymentRequest("s-1", total, new DateOnly(2026, 1, 30)), Json)).Content.ReadFromJsonAsync<PaymentResponse>(Json))!;
        Assert.Equal("Settled", ok.LoanStatus);
    }

    [Fact]
    public async Task Parallel_payments_on_one_loan_are_each_applied_once_against_the_right_balance()
    {
        var loan = await Disburse();
        var instalment = loan.Schedule[0].Outstanding;
        // Six payments of one instalment each arrive at the same moment: optimistic concurrency makes the losers
        // reload and re-apply, so together they must clear exactly the six instalments.
        var tasks = Enumerable.Range(1, 6).Select(i => _http.PostAsJsonAsync($"/loans/{loan.Id}/payments",
            new PaymentRequest($"par-{i}", instalment, new DateOnly(2026, 2, 15)), Json)).ToList();
        foreach (var t in tasks) Assert.Equal(HttpStatusCode.OK, (await t).StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServicingDbContext>();
        Assert.Equal(6, await db.Payments.CountAsync(p => p.LoanId == loan.Id));
        var view = (await _http.GetFromJsonAsync<LoanView>($"/loans/{loan.Id}", Json))!;
        Assert.Equal(6 * instalment, db.Payments.Where(p => p.LoanId == loan.Id).AsEnumerable().Sum(p => p.Amount));
        Assert.True(view.Schedule.Take(5).All(i => i.Paid));
    }

    [Fact]
    public async Task Kafka_payments_are_applied_once_and_bad_ones_are_dead_lettered()
    {
        var loan = await Disburse();
        var worker = factory.Services.GetRequiredService<KafkaConsumerWorker<PaymentsReceivedHandler>>();
        var msg = $$"""{"reference":"mm-1","loanId":"{{loan.Id}}","amount":{{loan.Schedule[0].Outstanding}},"currency":"NGN","paidOn":"2026-02-15"}""";
        Assert.Equal(ProcessOutcome.Handled, await worker.ProcessAsync("payments.received", loan.Id.ToString(), msg, null, default));
        Assert.Equal(ProcessOutcome.Handled, await worker.ProcessAsync("payments.received", loan.Id.ToString(), msg, null, default)); // redelivered

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ServicingDbContext>();
            Assert.Equal(1, await db.Payments.CountAsync(p => p.LoanId == loan.Id));
            var outbox = await db.Outbox.Where(m => m.Key == loan.Id.ToString()).ToListAsync();
            Assert.Single(outbox, m => m.Type == "PaymentApplied");
        }

        var unknown = $$"""{"reference":"mm-2","loanId":"{{Guid.NewGuid()}}","amount":100,"currency":"NGN","paidOn":"2026-02-15"}""";
        var wrongCurrency = $$"""{"reference":"mm-3","loanId":"{{loan.Id}}","amount":100,"currency":"KES","paidOn":"2026-02-15"}""";
        Assert.Equal(ProcessOutcome.DeadLettered, await worker.ProcessAsync("payments.received", "x", unknown, null, default));
        Assert.Equal(ProcessOutcome.DeadLettered, await worker.ProcessAsync("payments.received", "x", wrongCurrency, null, default));
        Assert.Equal(2, factory.Producer.Sent.Count(e => e.Topic == "payments.received.DLT"));
    }

    [Fact]
    public async Task Status_changes_are_published_through_the_outbox_keyed_by_loan()
    {
        var loan = await Disburse();
        await _http.PostAsync("/jobs/late-fees?asOf=2026-02-25", null);
        var dispatcher = factory.Services.GetRequiredService<OutboxDispatcher>();
        await dispatcher.DispatchPendingAsync(default);
        var evt = Assert.Single(factory.Producer.Sent, e => e.Topic == "loan.status-changed" && e.Key == loan.Id.ToString());
        Assert.Contains("\"status\":\"InArrears\"", evt.Payload);
        Assert.Contains("\"previousStatus\":\"Current\"", evt.Payload);
    }

    [Fact]
    public async Task Liveness_and_readiness_endpoints()
    {
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync("/health/ready")).StatusCode);
    }
}
