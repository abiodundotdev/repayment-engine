namespace RepaymentEngine.Domain;

public enum InterestMethod
{
    /// <summary>Interest on the remaining balance each month; equal instalments (annuity).</summary>
    ReducingBalance,
    /// <summary>Interest on the original principal for the whole term; common for short consumer loans.</summary>
    Flat,
}

public static class Money
{
    /// <summary>All money is rounded to 2 places with banker's rounding, so rounding errors do not drift one way.</summary>
    public static decimal Round(decimal v) => decimal.Round(v, 2, MidpointRounding.ToEven);
}

public static class ScheduleCalculator
{
    public static List<Instalment> Build(decimal principal, decimal annualRate, int months, DateOnly firstDue, InterestMethod method)
    {
        if (principal <= 0) throw new RepaymentRuleException("Principal must be positive.");
        if (months is < 1 or > 120) throw new RepaymentRuleException("Term must be 1 to 120 months.");
        if (annualRate is < 0 or > 2) throw new RepaymentRuleException("Annual rate must be between 0 and 200%.");

        var monthly = annualRate / 12m;
        var schedule = new List<Instalment>(months);
        var balance = principal;

        if (method == InterestMethod.Flat)
        {
            var interest = Money.Round(principal * monthly);
            var principalPart = Money.Round(principal / months);
            for (var n = 1; n <= months; n++)
            {
                var p = n == months ? balance : principalPart; // last instalment absorbs rounding
                schedule.Add(new Instalment(n, firstDue.AddMonths(n - 1), p, interest));
                balance -= p;
            }
            return schedule;
        }

        var payment = monthly == 0 ? Money.Round(principal / months)
            : Money.Round(principal * monthly / (1 - (decimal)Math.Pow(1 + (double)monthly, -months)));
        for (var n = 1; n <= months; n++)
        {
            var interest = Money.Round(balance * monthly);
            var p = n == months ? balance : payment - interest;
            schedule.Add(new Instalment(n, firstDue.AddMonths(n - 1), p, interest));
            balance -= p;
        }
        return schedule;
    }
}

public sealed class Instalment(int number, DateOnly dueDate, decimal principalDue, decimal interestDue)
{
    public int Number { get; private set; } = number;
    public DateOnly DueDate { get; private set; } = dueDate;
    public decimal PrincipalDue { get; private set; } = principalDue;
    public decimal InterestDue { get; internal set; } = interestDue;
    public decimal LateFeeDue { get; internal set; }
    public decimal PrincipalPaid { get; internal set; }
    public decimal InterestPaid { get; internal set; }
    public decimal LateFeePaid { get; internal set; }
    public bool LateFeeAssessed { get; internal set; }

    public decimal TotalDue => PrincipalDue + InterestDue + LateFeeDue;
    public decimal Outstanding => TotalDue - PrincipalPaid - InterestPaid - LateFeePaid;
    public bool IsPaid => Outstanding == 0m;

    private Instalment() : this(0, default, 0, 0) { } // EF Core
}

public sealed class RepaymentRuleException(string message) : Exception(message);
