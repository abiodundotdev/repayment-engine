using Microsoft.EntityFrameworkCore;
using RepaymentEngine.Domain;

namespace RepaymentEngine.Api.Infrastructure;

/// <summary>
/// Daily job: charges late fees and refreshes arrears status on every open loan. Each loan is saved on its own,
/// so one concurrency conflict (a payment landing at the same moment) skips that loan until the next run
/// instead of failing the whole batch. Running it twice in a day charges nothing twice. Status changes are written to the outbox with the fee.
/// </summary>
public sealed class LateFeeJob(IServiceScopeFactory scopes, TimeProvider clock, ILogger<LateFeeJob> log) : BackgroundService
{
    public async Task<int> RunAsync(DateOnly asOf, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ServicingDbContext>();
        var events = scope.ServiceProvider.GetRequiredService<LoanEvents>();
        var ids = await db.Loans.Where(l => l.Status != LoanStatus.Settled).Select(l => l.Id).ToListAsync(ct);
        var charged = 0;
        foreach (var id in ids)
        {
            var loan = await db.Loans.SingleAsync(l => l.Id == id, ct);
            var before = loan.Status;
            var n = loan.AssessLateFees(asOf);
            events.StatusChanged(loan, before, asOf); // e.g. Current -> InArrears, or a new arrears band, picked up by collections
            try { await db.SaveChangesAsync(ct); charged += n; }
            catch (DbUpdateConcurrencyException) { log.LogInformation("Loan {LoanId} changed during the run; retried tomorrow", id); }
            db.ChangeTracker.Clear();
        }
        return charged;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(24), clock);
        do
        {
            try { log.LogInformation("Late fees charged: {Count}", await RunAsync(DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Late fee run failed"); }
        } while (await timer.WaitForNextTickAsync(ct));
    }
}
