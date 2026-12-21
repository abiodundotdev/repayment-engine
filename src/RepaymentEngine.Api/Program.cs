using Azure.Monitor.OpenTelemetry.Exporter;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RepaymentEngine.Api.Endpoints;
using RepaymentEngine.Api.Infrastructure;
using RepaymentEngine.Domain;

var builder = WebApplication.CreateBuilder(args);

var cs = builder.Configuration.GetConnectionString("Servicing") ?? "Host=localhost;Database=servicing;Username=servicing;Password=servicing";
builder.Services.AddDbContext<ServicingDbContext>(o =>
{
    if (builder.Configuration["Database:Provider"] == "Sqlite") o.UseSqlite(cs); else o.UseNpgsql(cs);
});
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<LoanEvents>();
builder.Services.AddScoped<PaymentService>();
builder.Services.AddKafkaMessaging(builder.Configuration);
builder.Services.AddKafkaConsumer<PaymentsReceivedHandler>(builder.Configuration, builder.Configuration["Kafka:Topics:PaymentsReceived"] ?? "payments.received");
builder.Services.AddServiceBusTransport<PaymentsReceivedHandler>(builder.Configuration, "payments.received"); // Azure Service Bus when configured
builder.Services.AddSingleton<OutboxDispatcher>();
if (builder.Configuration["Outbox:Enabled"] != "false")
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OutboxDispatcher>());
builder.Services.AddSingleton<LateFeeJob>();
if (builder.Configuration["Jobs:LateFees"] != "false")
    builder.Services.AddHostedService(sp => sp.GetRequiredService<LateFeeJob>());
builder.Services.AddProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks().AddDbContextCheck<ServicingDbContext>("database", tags: ["ready"]);

// Telemetry: traces (HTTP, Kafka publish and consume), metrics (HTTP, .NET runtime) and logs over OTLP; JSON logs on stdout.
builder.Logging.AddJsonConsole(o => o.IncludeScopes = true);
builder.Logging.AddOpenTelemetry(o => { o.IncludeFormattedMessage = true; o.IncludeScopes = true; });
// Application Insights: set APPLICATIONINSIGHTS_CONNECTION_STRING and traces, metrics and logs are exported there too.
var appInsights = builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
builder.Services.AddOpenTelemetry()
    .ConfigureResource(r => r.AddService("repayment-engine", serviceVersion: "1.0.0"))
    .WithTracing(t => { t.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddSource(KafkaTelemetry.SourceName).AddSource("Azure.Messaging.ServiceBus.*").AddOtlpExporter(); if (!string.IsNullOrWhiteSpace(appInsights)) t.AddAzureMonitorTraceExporter(o => o.ConnectionString = appInsights); })
    .WithMetrics(m => { m.AddAspNetCoreInstrumentation().AddHttpClientInstrumentation().AddRuntimeInstrumentation().AddOtlpExporter(); if (!string.IsNullOrWhiteSpace(appInsights)) m.AddAzureMonitorMetricExporter(o => o.ConnectionString = appInsights); })
    .WithLogging(l => { l.AddOtlpExporter(); if (!string.IsNullOrWhiteSpace(appInsights)) l.AddAzureMonitorLogExporter(o => o.ConnectionString = appInsights); });

var app = builder.Build();
app.UseExceptionHandler(e => e.Run(async ctx =>
{
    var ex = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
    var (status, title) = ex switch
    {
        RepaymentRuleException => (422, "Repayment rule violated"),
        DbUpdateConcurrencyException => (409, "The loan changed while this request was processed; retry"),
        _ => (500, "Unexpected error"),
    };
    ctx.Response.StatusCode = status;
    await Results.Problem(title: title, detail: status == 422 ? ex!.Message : null, statusCode: status).ExecuteAsync(ctx);
}));
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<ServicingDbContext>().Database.EnsureCreated();

app.MapOpenApi();
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = c => c.Tags.Contains("ready") });
app.MapLoanEndpoints();
app.Run();

public partial class Program;
