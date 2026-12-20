namespace RepaymentEngine.Domain;

public enum LoanStatus { Current, InArrears, Settled }

public sealed record Allocation(decimal LateFees, decimal Interest, decimal Principal, decimal Unapplied)
{
    public decimal Applied => LateFees + Interest + Principal;
}

public sealed record PayoffQuote(DateOnly AsOf, decimal Principal, decimal AccruedInterest, decimal OverdueInterest, decimal LateFees)
{
    public decimal Total => Principal + AccruedInterest + OverdueInterest + LateFees;
}

/// <summary>
/// A disbursed loan and its repayment schedule. Payments are allocated oldest instalment first, and within an instalment
/// late fees, then interest, then principal (the usual regulatory "waterfall"), so arrears are cleared before anything else.
/// </summary>
public sealed class Loan
{
    public Guid Id { get; private set; }
    public string BorrowerId { get; private set; } = "";
    /// <summary>The origination application this loan came from, if any (echoed in status events).</summary>
    public Guid? ApplicationId { get; private set; }
    public string Currency { get; private set; } = "";
    public decimal Principal { get; private set; }
    public decimal AnnualRate { get; private set; }
    public InterestMethod Method { get; private set; }
    public DateOnly DisbursedOn { get; private set; }
    public int GraceDays { get; private set; }
    public decimal LateFeeRate { get; private set; }
    public decimal CustomerCredit { get; private set; }
    public LoanStatus Status { get; private set; }
    public int Version { get; private set; }
    /// <summary>Days past due when the last status event was published, so arrears bands are announced once each.</summary>
    public int LastReportedDaysPastDue { get; private set; }
    public List<Instalment> Instalments { get; private set; } = [];

    private Loan() { } // EF Core

    public static Loan Disburse(Guid id, string borrowerId, decimal principal, decimal annualRate, int months, DateOnly disbursedOn,
        InterestMethod method, string currency, int graceDays = 3, decimal lateFeeRate = 0.05m, Guid? applicationId = null) => new()
    {
        Id = id, ApplicationId = applicationId, BorrowerId = borrowerId, Principal = principal, AnnualRate = annualRate, Method = method,
        DisbursedOn = disbursedOn, GraceDays = graceDays, LateFeeRate = lateFeeRate, Currency = currency.ToUpperInvariant(),
        Instalments = ScheduleCalculator.Build(principal, annualRate, months, disbursedOn.AddMonths(1), method),
        Status = LoanStatus.Current,
    };

    public decimal PrincipalOutstanding => Instalments.Sum(i => i.PrincipalDue - i.PrincipalPaid);

    public decimal AmountOverdue(DateOnly asOf) => Instalments.Where(i => i.DueDate < asOf).Sum(i => i.Outstanding);

    public void MarkReported(int daysPastDue) => LastReportedDaysPastDue = daysPastDue;

    public int DaysPastDue(DateOnly asOf)
    {
        var oldest = Instalments.Where(i => !i.IsPaid && i.DueDate < asOf).OrderBy(i => i.DueDate).FirstOrDefault();
        return oldest is null ? 0 : asOf.DayNumber - oldest.DueDate.DayNumber;
    }

    /// <summary>Charges a one-off late fee on each instalment still unpaid after the grace period. Safe to run daily.</summary>
    public int AssessLateFees(DateOnly asOf)
    {
        var charged = 0;
        foreach (var i in Instalments.Where(i => !i.IsPaid && !i.LateFeeAssessed && asOf > i.DueDate.AddDays(GraceDays)))
        {
            i.LateFeeDue = Money.Round((i.PrincipalDue + i.InterestDue - i.PrincipalPaid - i.InterestPaid) * LateFeeRate);
            i.LateFeeAssessed = true;
            charged++;
        }
        RefreshStatus(asOf);
        if (charged > 0) Version++;
        return charged;
    }

    public Allocation ApplyPayment(decimal amount, DateOnly paidOn)
    {
        if (Status == LoanStatus.Settled) throw new RepaymentRuleException("Loan is already settled.");
        if (amount <= 0) throw new RepaymentRuleException("Payment must be positive.");

        decimal fees = 0, interest = 0, principal = 0, left = amount;
        foreach (var i in Instalments.Where(i => !i.IsPaid).OrderBy(i => i.Number))
        {
            if (left == 0) break;
            var f = Math.Min(left, i.LateFeeDue - i.LateFeePaid); i.LateFeePaid += f; left -= f; fees += f;
            var n = Math.Min(left, i.InterestDue - i.InterestPaid); i.InterestPaid += n; left -= n; interest += n;
            var p = Math.Min(left, i.PrincipalDue - i.PrincipalPaid); i.PrincipalPaid += p; left -= p; principal += p;
        }
        CustomerCredit += left; // overpayment is held as credit, never silently kept
        RefreshStatus(paidOn);
        Version++;
        return new Allocation(fees, interest, principal, left);
    }

    /// <summary>
    /// Amount to close the loan today: remaining principal, interest accrued day by day in the current period,
    /// interest already overdue and unpaid late fees. Future interest is not charged (early settlement rebate).
    /// </summary>
    public PayoffQuote QuotePayoff(DateOnly asOf)
    {
        var overdueInterest = Instalments.Where(i => i.DueDate <= asOf).Sum(i => i.InterestDue - i.InterestPaid);
        var fees = Instalments.Sum(i => i.LateFeeDue - i.LateFeePaid);
        var current = Instalments.Where(i => i.DueDate > asOf).OrderBy(i => i.DueDate).FirstOrDefault();
        var accrued = 0m;
        if (current is not null && Method == InterestMethod.ReducingBalance)
        {
            var periodStart = current.Number == 1 ? DisbursedOn : current.DueDate.AddMonths(-1);
            var days = asOf.DayNumber - periodStart.DayNumber;
            var periodDays = current.DueDate.DayNumber - periodStart.DayNumber;
            accrued = Money.Round((current.InterestDue - current.InterestPaid) * days / periodDays);
        }
        else if (current is not null)
            accrued = current.InterestDue - current.InterestPaid; // flat-rate loans charge the period's interest in full
        return new PayoffQuote(asOf, PrincipalOutstanding, accrued, overdueInterest, fees);
    }

    /// <summary>Closes the loan for the quoted amount and waives the interest of later periods.</summary>
    public Allocation Settle(decimal amount, DateOnly paidOn)
    {
        var quote = QuotePayoff(paidOn);
        if (amount < quote.Total) throw new RepaymentRuleException($"Settlement needs {quote.Total:N2}; received {amount:N2}.");
        var current = Instalments.Where(i => i.DueDate > paidOn).OrderBy(i => i.DueDate).FirstOrDefault();
        foreach (var i in Instalments.Where(i => i.DueDate > paidOn))
        {
            var keep = i == current ? quote.AccruedInterest + i.InterestPaid : i.InterestPaid;
            i.InterestDue = keep; // waive unearned interest
        }
        return ApplyPayment(amount, paidOn);
    }

    private void RefreshStatus(DateOnly asOf) =>
        Status = Instalments.All(i => i.IsPaid) ? LoanStatus.Settled : DaysPastDue(asOf) > 0 ? LoanStatus.InArrears : LoanStatus.Current;
}
