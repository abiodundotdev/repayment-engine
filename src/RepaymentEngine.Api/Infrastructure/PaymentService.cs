using Microsoft.EntityFrameworkCore;
using RepaymentEngine.Domain;

namespace RepaymentEngine.Api.Infrastructure;

public sealed record PaymentResult(bool Duplicate, decimal LateFees, decimal Interest, decimal Principal, decimal Unapplied, LoanStatus LoanStatus);

/// <summary>
/// Applies a payment (from the API or Kafka) to a loan. Shared by both entry points so the rules cannot drift.
///
/// Concurrency: the loan row carries a Version concurrency token. Two payments landing on one loan at the same moment
/// both read version N; the first commit wins and the second gets DbUpdateConcurrencyException. That loser reloads
/// the loan and re-applies its payment to the fresh balance (up to MaxAttempts), so every payment is allocated
/// exactly once against the right balance and none is lost or double-counted. Kafka adds a second layer: payments
/// are keyed by loan id, so one consumer handles a loan's payments in order.
/// </summary>
public sealed class PaymentService(ServicingDbContext db, LoanEvents events, TimeProvider clock, ILogger<PaymentService> log)
{
    public const int MaxAttempts = 5;

    public async Task<PaymentResult?> ApplyAsync(Guid loanId, string reference, decimal amount, DateOnly paidOn, string kind, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var previous = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.LoanId == loanId && p.Reference == reference, ct);
            var loan = await db.Loans.FirstOrDefaultAsync(l => l.Id == loanId, ct);
            if (loan is null) return null;
            if (previous is not null) return new(true, previous.LateFees, previous.Interest, previous.Principal, previous.Unapplied, loan.Status);

            var before = loan.Status;
            var a = kind == "Settlement" ? loan.Settle(amount, paidOn) : loan.ApplyPayment(amount, paidOn);
            db.Payments.Add(new PaymentRecord
            {
                LoanId = loanId, Reference = reference, Kind = kind, Amount = amount, PaidOn = paidOn,
                LateFees = a.LateFees, Interest = a.Interest, Principal = a.Principal, Unapplied = a.Unapplied,
            });
            events.PaymentApplied(new PaymentApplied(loanId, reference, kind, amount, a.LateFees, a.Interest, a.Principal, a.Unapplied, loan.Status.ToString(), clock.GetUtcNow()));
            events.StatusChanged(loan, before, paidOn);
            try
            {
                await db.SaveChangesAsync(ct); // loan, payment row and events commit together
                return new(false, a.LateFees, a.Interest, a.Principal, a.Unapplied, loan.Status);
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxAttempts)
            {
                log.LogInformation("Loan {LoanId} changed concurrently; re-applying payment {Reference} (attempt {Attempt})", loanId, reference, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5, 25) * attempt), ct);
            }
            catch (DbUpdateException) when (attempt < MaxAttempts)
            {
                // Usually the same reference applied by a parallel request (unique index): the next loop returns it
                // as a duplicate. Anything else is retried the same way and surfaces after MaxAttempts.
                if (await StillNew(loanId, reference, ct)) await Task.Delay(TimeSpan.FromMilliseconds(10 * attempt), ct);
            }
        }
    }

    private async Task<bool> StillNew(Guid loanId, string reference, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        return !await db.Payments.AnyAsync(p => p.LoanId == loanId && p.Reference == reference, ct);
    }
}
