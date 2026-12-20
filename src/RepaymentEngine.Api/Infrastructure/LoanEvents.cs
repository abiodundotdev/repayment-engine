using System.Text.Json;
using System.Text.Json.Serialization;
using RepaymentEngine.Domain;

namespace RepaymentEngine.Api.Infrastructure;

public sealed record LoanStatusChanged(Guid LoanId, Guid? ApplicationId, string BorrowerId, string Status, string PreviousStatus, int DaysPastDue,
    decimal AmountOverdue, decimal PrincipalOutstanding, string Currency, DateTimeOffset At);

public sealed record PaymentApplied(Guid LoanId, string Reference, string Kind, decimal Amount, decimal LateFees, decimal Interest, decimal Principal,
    decimal Unapplied, string LoanStatus, DateTimeOffset At);

/// <summary>Writes loan events to the outbox (same DbContext, so they commit with the loan change).</summary>
public sealed class LoanEvents(ServicingDbContext db, IConfiguration config, TimeProvider clock)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>
    /// Publishes when the status changes, or when days past due crosses an arrears band (1, 8, 31, 61, 91 days),
    /// which is what collections acts on. Within a band nothing is published, so a daily job does not flood the topic.
    /// </summary>
    public void StatusChanged(Loan loan, LoanStatus previous, DateOnly asOf)
    {
        var dpd = loan.Status == LoanStatus.Settled ? 0 : loan.DaysPastDue(asOf);
        if (loan.Status == previous && Band(dpd) == Band(loan.LastReportedDaysPastDue)) return;
        loan.MarkReported(dpd);
        Add(config["Kafka:Topics:LoanStatus"] ?? "loan.status-changed", loan.Id, "LoanStatusChanged",
            new LoanStatusChanged(loan.Id, loan.ApplicationId, loan.BorrowerId, loan.Status.ToString(), previous.ToString(), dpd,
                loan.Status == LoanStatus.Settled ? 0 : loan.AmountOverdue(asOf), loan.PrincipalOutstanding, loan.Currency, clock.GetUtcNow()));
    }

    private static int Band(int dpd) => dpd switch { <= 0 => 0, <= 7 => 1, <= 30 => 2, <= 60 => 3, <= 90 => 4, _ => 5 };

    public void PaymentApplied(PaymentApplied e) => Add(config["Kafka:Topics:PaymentsApplied"] ?? "loan.payments-applied", e.LoanId, "PaymentApplied", e);

    private void Add<T>(string topic, Guid loanId, string type, T payload) => db.Outbox.Add(new OutboxMessage
    {
        MessageId = Guid.NewGuid(), Type = type, Topic = topic, Key = loanId.ToString(),
        Payload = JsonSerializer.Serialize(payload, Json), CreatedAt = clock.GetUtcNow(),
    });
}
