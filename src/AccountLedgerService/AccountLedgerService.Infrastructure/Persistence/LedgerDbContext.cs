using AccountLedgerService.Domain.Accounts;
using AccountLedgerService.Domain.Holds;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using AccountLedgerService.Infrastructure.Persistence.Configurations;
using Banking.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AccountLedgerService.Infrastructure.Persistence;

/// <summary>
/// The Account + Ledger bounded context's database.
/// </summary>
/// <remarks>
/// <para><b>One DbContext = one consistency boundary.</b> Accounts, holds, journal entries,
/// financial transactions, the outbox, the inbox and the idempotency records all live here, which
/// is exactly what lets a transfer update two balances, write a balanced journal entry and enqueue
/// an integration event inside a single <c>COMMIT</c>. Split them across databases and you need a
/// saga to get back a property you had for free (ADR-0003).</para>
///
/// <para><b>Never injected into a controller.</b> Controllers depend on handler interfaces; the
/// handlers depend on repository interfaces; only the repositories touch this type. That is what
/// keeps "no business logic in controllers" structurally true rather than a review comment.</para>
/// </remarks>
public sealed class LedgerDbContext(DbContextOptions<LedgerDbContext> options)
    : DbContext(options), IMessagingDbContext
{
    public DbSet<BankAccount> Accounts => Set<BankAccount>();

    public DbSet<Hold> Holds => Set<Hold>();

    public DbSet<JournalEntry> JournalEntries => Set<JournalEntry>();

    public DbSet<LedgerLine> LedgerLines => Set<LedgerLine>();

    public DbSet<FinancialTransaction> Transactions => Set<FinancialTransaction>();

    /// <summary>Local projection of customers, fed by the CustomerCreated consumer.</summary>
    public DbSet<CustomerSnapshot> CustomerSnapshots => Set<CustomerSnapshot>();

    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public DbSet<InboxMessage> InboxMessages => Set<InboxMessage>();

    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    /// <summary>Supplies account numbers. A SEQUENCE is transaction-safe; MAX(id)+1 is not.</summary>
    public const string AccountSerialSequence = "account_number_serial";

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.HasSequence<long>(AccountSerialSequence).StartsAt(100_000_001).IncrementsBy(1);

        modelBuilder.ApplyConfiguration(new BankAccountConfiguration());
        modelBuilder.ApplyConfiguration(new HoldConfiguration());
        modelBuilder.ApplyConfiguration(new JournalEntryConfiguration());
        modelBuilder.ApplyConfiguration(new LedgerLineConfiguration());
        modelBuilder.ApplyConfiguration(new FinancialTransactionConfiguration());
        modelBuilder.ApplyConfiguration(new CustomerSnapshotConfiguration());

        modelBuilder.AddMessagingTables();

        base.OnModelCreating(modelBuilder);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);

        // Every money column in this schema is numeric(19,4): 4 decimal places leaves headroom for
        // 3-dp currencies without ever using binary floating point.
        configurationBuilder.Properties<decimal>().HavePrecision(19, 4);

        // All DateTime values in this system are UTC. `timestamp with time zone` makes PostgreSQL
        // reject a naive local timestamp instead of silently reinterpreting it.
        configurationBuilder.Properties<DateTime>().HaveColumnType("timestamptz");

        base.ConfigureConventions(configurationBuilder);
    }
}

/// <summary>
/// The ledger's own copy of the few customer facts it needs.
/// </summary>
/// <remarks>
/// Data owned by another service, replicated deliberately and asynchronously. It is NOT a foreign
/// key into CustomerService's tables - that would be a shared database, and would make opening an
/// account impossible whenever the customer service is down.
/// </remarks>
public sealed class CustomerSnapshot
{
    private CustomerSnapshot() => Status = string.Empty;

    public CustomerSnapshot(Guid customerId, string status, DateTime updatedAtUtc)
    {
        CustomerId = customerId;
        Status = status;
        UpdatedAtUtc = updatedAtUtc;
    }

    public Guid CustomerId { get; private set; }

    public string Status { get; private set; }

    public DateTime UpdatedAtUtc { get; private set; }

    public void Update(string status, DateTime updatedAtUtc)
    {
        Status = status;
        UpdatedAtUtc = updatedAtUtc;
    }
}
