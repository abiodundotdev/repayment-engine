using Microsoft.EntityFrameworkCore;
using RepaymentEngine.Api.Infrastructure;
using RepaymentEngine.Domain;

namespace RepaymentEngine.Api.Endpoints;

public sealed record DisburseRequest(string BorrowerId, decimal Principal, decimal AnnualRate, int Months, DateOnly DisbursedOn, InterestMethod Method, string Currency, Guid? ApplicationId = null);
public sealed record PaymentRequest(string Reference, decimal Amount, DateOnly PaidOn);
public sealed record InstalmentView(int Number, DateOnly DueDate, decimal PrincipalDue, decimal InterestDue, decimal LateFeeDue, decimal Outstanding, bool Paid);
public sealed record LoanView(Guid Id, string BorrowerId, string Currency, decimal Principal, decimal AnnualRate, string Method, string Status,
    decimal PrincipalOutstanding, decimal CustomerCredit, int DaysPastDue, IReadOnlyList<InstalmentView> Schedule);
public sealed record PaymentResponse(bool Duplicate, decimal LateFees, decimal Interest, decimal Principal, decimal Unapplied, string LoanStatus);

public static class LoanEndpoints
{
    public static void MapLoanEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/loans").WithTags("Loans");

        g.MapPost("/", async (DisburseRequest r, ServicingDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var loan = Loan.Disburse(Guid.NewGuid(), r.BorrowerId, r.Principal, r.AnnualRate, r.Months, r.DisbursedOn, r.Method, r.Currency, applicationId: r.ApplicationId);
            db.Loans.Add(loan);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/loans/{loan.Id}", View(loan, Today(clock)));
        });

        g.MapGet("/{id:guid}", async (Guid id, ServicingDbContext db, TimeProvider clock, CancellationToken ct) =>
            await db.Loans.AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, ct) is { } loan ? Results.Ok(View(loan, Today(clock))) : Results.NotFound());

        g.MapPost("/{id:guid}/payments", (Guid id, PaymentRequest r, PaymentService payments, CancellationToken ct) => Pay(id, r, "Instalment", payments, ct));

        g.MapGet("/{id:guid}/payoff-quote", async (Guid id, DateOnly? asOf, ServicingDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var loan = await db.Loans.AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, ct);
            if (loan is null) return Results.NotFound();
            var q = loan.QuotePayoff(asOf ?? Today(clock));
            return Results.Ok(new { q.AsOf, q.Principal, q.AccruedInterest, q.OverdueInterest, q.LateFees, q.Total });
        });

        g.MapPost("/{id:guid}/settlement", (Guid id, PaymentRequest r, PaymentService payments, CancellationToken ct) => Pay(id, r, "Settlement", payments, ct));

        app.MapPost("/jobs/late-fees", async (DateOnly? asOf, LateFeeJob job, TimeProvider clock, CancellationToken ct) =>
            Results.Ok(new { charged = await job.RunAsync(asOf ?? Today(clock), ct) })).WithTags("Jobs");
    }

    private static async Task<IResult> Pay(Guid id, PaymentRequest r, string kind, PaymentService payments, CancellationToken ct) =>
        await payments.ApplyAsync(id, r.Reference, r.Amount, r.PaidOn, kind, ct) is { } a
            ? Results.Ok(new PaymentResponse(a.Duplicate, a.LateFees, a.Interest, a.Principal, a.Unapplied, a.LoanStatus.ToString()))
            : Results.NotFound();

    private static DateOnly Today(TimeProvider clock) => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    private static LoanView View(Loan l, DateOnly today) => new(l.Id, l.BorrowerId, l.Currency, l.Principal, l.AnnualRate, l.Method.ToString(),
        l.Status.ToString(), l.PrincipalOutstanding, l.CustomerCredit, l.DaysPastDue(today),
        l.Instalments.OrderBy(i => i.Number).Select(i => new InstalmentView(i.Number, i.DueDate, i.PrincipalDue, i.InterestDue, i.LateFeeDue, i.Outstanding, i.IsPaid)).ToList());
}
