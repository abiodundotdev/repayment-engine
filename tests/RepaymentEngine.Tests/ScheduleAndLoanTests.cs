using RepaymentEngine.Domain;

namespace RepaymentEngine.Tests;

public class ScheduleAndLoanTests
{
    private static readonly DateOnly Disbursed = new(2026, 1, 15);

    private static Loan NewLoan(InterestMethod method = InterestMethod.ReducingBalance, decimal principal = 120_000m) =>
        Loan.Disburse(Guid.NewGuid(), "b-1", principal, 0.24m, 12, Disbursed, method, "ngn");

    [Fact]
    public void Reducing_balance_schedule_repays_principal_exactly_with_equal_instalments()
    {
        var s = ScheduleCalculator.Build(120_000m, 0.24m, 12, Disbursed.AddMonths(1), InterestMethod.ReducingBalance);
        Assert.Equal(12, s.Count);
        Assert.Equal(120_000m, s.Sum(i => i.PrincipalDue));
        Assert.Equal(2_400m, s[0].InterestDue);              // 2% of 120,000
        Assert.True(s[11].InterestDue < s[0].InterestDue);   // interest falls as the balance falls
        var totals = s.Take(11).Select(i => i.TotalDue).Distinct().ToList();
        Assert.Single(totals);                               // annuity: same payment every month
        Assert.Equal(new DateOnly(2026, 2, 15), s[0].DueDate);
    }

    [Fact]
    public void Flat_schedule_charges_interest_on_the_original_principal()
    {
        var s = ScheduleCalculator.Build(100_000m, 0.24m, 3, Disbursed, InterestMethod.Flat);
        Assert.All(s, i => Assert.Equal(2_000m, i.InterestDue));
        Assert.Equal(100_000m, s.Sum(i => i.PrincipalDue)); // last instalment absorbs the rounding cent
    }

    [Fact]
    public void Payment_clears_late_fees_then_interest_then_principal_oldest_first()
    {
        var loan = NewLoan();
        loan.AssessLateFees(new DateOnly(2026, 2, 20)); // 1st instalment 5 days late, grace 3
        var fee = loan.Instalments[0].LateFeeDue;
        Assert.True(fee > 0);
        Assert.Equal(LoanStatus.InArrears, loan.Status);

        var a = loan.ApplyPayment(fee + 2_400m + 100m, new DateOnly(2026, 2, 20));
        Assert.Equal(fee, a.LateFees);
        Assert.Equal(2_400m, a.Interest);
        Assert.Equal(100m, a.Principal);
        Assert.Equal(0m, a.Unapplied);
    }

    [Fact]
    public void Late_fees_are_charged_once_and_only_after_grace()
    {
        var loan = NewLoan();
        Assert.Equal(0, loan.AssessLateFees(new DateOnly(2026, 2, 18))); // within grace
        Assert.Equal(1, loan.AssessLateFees(new DateOnly(2026, 2, 19)));
        Assert.Equal(0, loan.AssessLateFees(new DateOnly(2026, 2, 25))); // already charged
        Assert.Equal(10, loan.DaysPastDue(new DateOnly(2026, 2, 25)));
    }

    [Fact]
    public void Overpayment_is_held_as_customer_credit_and_full_repayment_settles()
    {
        var loan = NewLoan(principal: 12_000m);
        var total = loan.Instalments.Sum(i => i.TotalDue);
        var a = loan.ApplyPayment(total + 500m, Disbursed.AddDays(5));
        Assert.Equal(500m, a.Unapplied);
        Assert.Equal(500m, loan.CustomerCredit);
        Assert.Equal(LoanStatus.Settled, loan.Status);
        Assert.Throws<RepaymentRuleException>(() => loan.ApplyPayment(1m, Disbursed.AddDays(6)));
    }

    [Fact]
    public void Early_settlement_charges_accrued_interest_only_and_waives_the_rest()
    {
        var loan = NewLoan();
        var asOf = new DateOnly(2026, 1, 30); // half way through the first period
        var q = loan.QuotePayoff(asOf);
        Assert.Equal(120_000m, q.Principal);
        Assert.InRange(q.AccruedInterest, 1_100m, 1_300m); // about half of 2,400
        Assert.Equal(0m, q.OverdueInterest);

        var scheduledInterest = loan.Instalments.Sum(i => i.InterestDue);
        loan.Settle(q.Total, asOf);
        Assert.Equal(LoanStatus.Settled, loan.Status);
        Assert.True(loan.Instalments.Sum(i => i.InterestDue) < scheduledInterest);
        Assert.Throws<RepaymentRuleException>(() => NewLoan().Settle(1_000m, asOf));
    }

    [Theory]
    [InlineData(0, 12, 0.2)]
    [InlineData(1000, 0, 0.2)]
    [InlineData(1000, 12, 3.0)]
    public void Invalid_terms_are_rejected(decimal principal, int months, decimal rate) =>
        Assert.Throws<RepaymentRuleException>(() => ScheduleCalculator.Build(principal, rate, months, Disbursed, InterestMethod.ReducingBalance));
}
