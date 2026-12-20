using Microsoft.EntityFrameworkCore;
using RepaymentEngine.Domain;

namespace RepaymentEngine.Api.Infrastructure;

public sealed class PaymentRecord
{
    public long Id { get; set; }
    public Guid LoanId { get; set; }
    public string Reference { get; set; } = "";
    public string Kind { get; set; } = "Instalment";
    public decimal Amount { get; set; }
    public DateOnly PaidOn { get; set; }
    public decimal LateFees { get; set; }
    public decimal Interest { get; set; }
    public decimal Principal { get; set; }
    public decimal Unapplied { get; set; }
}

/// <summary>Transactional outbox: events commit with the loan change, then the dispatcher publishes them to Kafka.</summary>
public sealed class OutboxMessage
{
    public long Id { get; set; }
    public Guid MessageId { get; set; }
    public string Type { get; set; } = "";
    public string Topic { get; set; } = "";
    /// <summary>Kafka key: the loan id, so one loan's events stay in order on one partition.</summary>
    public string Key { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public string? LastError { get; set; }
}

public sealed class ServicingDbContext(DbContextOptions<ServicingDbContext> options) : DbContext(options)
{
    public DbSet<Loan> Loans => Set<Loan>();
    public DbSet<PaymentRecord> Payments => Set<PaymentRecord>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Loan>(e =>
        {
            e.ToTable("loans");
            e.HasKey(x => x.Id);
            e.Property(x => x.Version).IsConcurrencyToken(); // optimistic locking: a stale write fails instead of overwriting
            e.Property(x => x.Method).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => x.Status);
            foreach (var p in new[] { nameof(Loan.Principal), nameof(Loan.CustomerCredit) }) e.Property(p).HasPrecision(18, 2);
            e.Property(x => x.AnnualRate).HasPrecision(6, 4);
            e.Property(x => x.LateFeeRate).HasPrecision(6, 4);
            e.Ignore(x => x.PrincipalOutstanding);
            e.OwnsMany(x => x.Instalments, i =>
            {
                i.ToTable("instalments");
                i.WithOwner().HasForeignKey("LoanId");
                i.HasKey("LoanId", nameof(Instalment.Number));
                foreach (var p in new[] { "PrincipalDue", "InterestDue", "LateFeeDue", "PrincipalPaid", "InterestPaid", "LateFeePaid" })
                    i.Property(p).HasPrecision(18, 2);
                i.Ignore(x => x.TotalDue); i.Ignore(x => x.Outstanding); i.Ignore(x => x.IsPaid);
            });
            e.Navigation(x => x.Instalments).AutoInclude();
        });
        b.Entity<PaymentRecord>(e =>
        {
            e.ToTable("payments");
            e.HasIndex(x => new { x.LoanId, x.Reference }).IsUnique(); // idempotency: one row per provider reference
            foreach (var p in new[] { "Amount", "LateFees", "Interest", "Principal", "Unapplied" }) e.Property(p).HasPrecision(18, 2);
        });
        b.Entity<OutboxMessage>(e =>
        {
            e.ToTable("outbox_messages");
            e.HasIndex(x => x.DispatchedAt);
            e.HasIndex(x => x.MessageId).IsUnique();
        });
    }
}
