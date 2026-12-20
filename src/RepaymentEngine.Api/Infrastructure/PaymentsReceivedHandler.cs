using System.Text.Json;
using RepaymentEngine.Domain;

namespace RepaymentEngine.Api.Infrastructure;

public sealed record PaymentReceived(string Reference, Guid LoanId, decimal Amount, string Currency, DateOnly PaidOn);

/// <summary>
/// Consumes payments.received (from the payment platform) and applies each payment to its loan. Idempotent on the
/// payment reference. An unknown loan, a currency mismatch or a payment to a settled loan cannot be fixed by
/// retrying, so those go to the dead-letter topic for the operations team (for example to refund).
/// </summary>
public sealed class PaymentsReceivedHandler(PaymentService payments, ServicingDbContext db) : IMessageHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task HandleAsync(string topic, string key, string payload, CancellationToken ct)
    {
        var p = JsonSerializer.Deserialize<PaymentReceived>(payload, Json) ?? throw new NonRetryableMessageException("Empty message");
        if (string.IsNullOrWhiteSpace(p.Reference) || p.Amount <= 0) throw new NonRetryableMessageException("Payment needs a reference and a positive amount.");
        var loan = await db.Loans.FindAsync([p.LoanId], ct) ?? throw new NonRetryableMessageException($"Unknown loan {p.LoanId}.");
        if (!string.Equals(loan.Currency, p.Currency, StringComparison.OrdinalIgnoreCase))
            throw new NonRetryableMessageException($"Payment currency {p.Currency} does not match loan currency {loan.Currency}.");
        try
        {
            await payments.ApplyAsync(p.LoanId, p.Reference, p.Amount, p.PaidOn, "Instalment", ct);
        }
        catch (RepaymentRuleException e)
        {
            throw new NonRetryableMessageException(e.Message, e);
        }
    }
}
