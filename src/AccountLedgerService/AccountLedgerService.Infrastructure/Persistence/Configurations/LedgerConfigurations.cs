using AccountLedgerService.Domain.Accounts;
using AccountLedgerService.Domain.Holds;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AccountLedgerService.Infrastructure.Persistence.Configurations;

/// <summary>Value converters for the strongly typed ids, declared once.</summary>
internal static class IdConverters
{
    public static PropertyBuilder<AccountId> AsAccountId(this PropertyBuilder<AccountId> b) =>
        b.HasConversion(id => id.Value, value => new AccountId(value)).HasColumnType("uuid");

    public static PropertyBuilder<AccountId?> AsAccountId(this PropertyBuilder<AccountId?> b) =>
        b.HasConversion(
            id => id!.Value.Value,
            value => new AccountId(value)).HasColumnType("uuid");

    public static PropertyBuilder<CustomerId> AsCustomerId(this PropertyBuilder<CustomerId> b) =>
        b.HasConversion(id => id.Value, value => new CustomerId(value)).HasColumnType("uuid");

    public static PropertyBuilder<TransactionId> AsTransactionId(this PropertyBuilder<TransactionId> b) =>
        b.HasConversion(id => id.Value, value => new TransactionId(value)).HasColumnType("uuid");

    public static PropertyBuilder<TransactionId?> AsTransactionId(this PropertyBuilder<TransactionId?> b) =>
        b.HasConversion(id => id!.Value.Value, value => new TransactionId(value)).HasColumnType("uuid");

    public static PropertyBuilder<JournalEntryId> AsJournalEntryId(this PropertyBuilder<JournalEntryId> b) =>
        b.HasConversion(id => id.Value, value => new JournalEntryId(value)).HasColumnType("uuid");

    public static PropertyBuilder<JournalEntryId?> AsJournalEntryId(this PropertyBuilder<JournalEntryId?> b) =>
        b.HasConversion(id => id!.Value.Value, value => new JournalEntryId(value)).HasColumnType("uuid");

    public static PropertyBuilder<HoldId> AsHoldId(this PropertyBuilder<HoldId> b) =>
        b.HasConversion(id => id.Value, value => new HoldId(value)).HasColumnType("uuid");

    public static PropertyBuilder<HoldId?> AsHoldId(this PropertyBuilder<HoldId?> b) =>
        b.HasConversion(id => id!.Value.Value, value => new HoldId(value)).HasColumnType("uuid");
}

/// <summary>
/// Maps <see cref="BankAccount"/>.
/// </summary>
/// <remarks>
/// <para>The balance columns are mapped from PRIVATE FIELDS (<c>_ledgerBalance</c> etc.), not from
/// public properties. That is what lets the aggregate expose <c>Money</c> and refuse to let anyone
/// assign a balance, while EF still reads and writes plain <c>numeric</c> columns. The public
/// <c>Money</c> properties are explicitly ignored because they are computed.</para>
/// </remarks>
internal sealed class BankAccountConfiguration : IEntityTypeConfiguration<BankAccount>
{
    public void Configure(EntityTypeBuilder<BankAccount> builder)
    {
        builder.ToTable("accounts");
        builder.HasKey(a => a.Id);

        builder.Property(a => a.Id).HasColumnName("id").AsAccountId();
        builder.Property(a => a.CustomerId).HasColumnName("customer_id").AsCustomerId();

        builder.Property<string>("_accountNumber")
            .HasColumnName("account_number").HasMaxLength(34).IsRequired();
        builder.Property<string>("_currencyCode")
            .HasColumnName("currency").HasMaxLength(3).IsFixedLength().IsRequired();
        builder.Property<decimal>("_ledgerBalance")
            .HasColumnName("ledger_balance").HasColumnType("numeric(19,4)").IsRequired();
        builder.Property<decimal>("_heldAmount")
            .HasColumnName("held_amount").HasColumnType("numeric(19,4)").IsRequired();
        builder.Property<decimal>("_overdraftLimit")
            .HasColumnName("overdraft_limit").HasColumnType("numeric(19,4)").IsRequired();
        builder.Property<decimal>("_lowBalanceThreshold")
            .HasColumnName("low_balance_threshold").HasColumnType("numeric(19,4)").IsRequired();

        builder.Property(a => a.Status).HasColumnName("status").HasConversion<int>().IsRequired();
        builder.Property(a => a.OpenedAtUtc).HasColumnName("opened_at_utc");
        builder.Property(a => a.UpdatedAtUtc).HasColumnName("updated_at_utc");
        builder.Property(a => a.ActivatedAtUtc).HasColumnName("activated_at_utc");
        builder.Property(a => a.BlockedAtUtc).HasColumnName("blocked_at_utc");
        builder.Property(a => a.ClosedAtUtc).HasColumnName("closed_at_utc");

        // OPTIMISTIC CONCURRENCY via PostgreSQL's system column xmin - the transaction id that
        // last wrote the row. Maintained by the engine, so it can never be forgotten by app code.
        // EF appends `WHERE xmin = @original` to every UPDATE and throws when 0 rows match.
        builder.Property(a => a.Version)
            .HasColumnName("xmin")
            .HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate()
            .IsConcurrencyToken();

        builder.HasMany(a => a.Holds)
            .WithOne()
            .HasForeignKey(h => h.AccountId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(a => a.Holds)
            .HasField("_holds")
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        // Computed projections over the private fields: not columns.
        builder.Ignore(a => a.LedgerBalance);
        builder.Ignore(a => a.AvailableBalance);
        builder.Ignore(a => a.SpendableBalance);
        builder.Ignore(a => a.HeldAmount);
        builder.Ignore(a => a.OverdraftPolicy);
        builder.Ignore(a => a.LowBalanceThreshold);
        builder.Ignore(a => a.Currency);
        builder.Ignore(a => a.AccountNumber);
        builder.Ignore(a => a.AccountNumberMasked);
        builder.Ignore(a => a.DomainEvents);

        // An account number is customer-facing and must be globally unique.
        builder.HasIndex("_accountNumber").IsUnique().HasDatabaseName("ux_accounts_account_number");

        // Serves GET /customers/{id}/accounts without a scan.
        builder.HasIndex(a => a.CustomerId).HasDatabaseName("ix_accounts_customer_id");

        // PARTIAL index: operational queries ("all live accounts") skip closed history entirely.
        builder.HasIndex(a => a.Status)
            .HasDatabaseName("ix_accounts_active")
            .HasFilter("status = 1");
    }
}

internal sealed class HoldConfiguration : IEntityTypeConfiguration<Hold>
{
    public void Configure(EntityTypeBuilder<Hold> builder)
    {
        builder.ToTable("holds");
        builder.HasKey(h => h.Id);

        builder.Property(h => h.Id).HasColumnName("id").AsHoldId();
        builder.Property(h => h.AccountId).HasColumnName("account_id").AsAccountId();
        builder.Property<decimal>("_amount").HasColumnName("amount").HasColumnType("numeric(19,4)");
        builder.Property<string>("_currencyCode").HasColumnName("currency").HasMaxLength(3).IsFixedLength();
        builder.Property(h => h.Status).HasColumnName("status").HasConversion<int>();
        builder.Property(h => h.Reason).HasColumnName("reason").HasMaxLength(200).IsRequired();
        builder.Property(h => h.ExternalReference).HasColumnName("external_reference").HasMaxLength(100);
        builder.Property(h => h.PlacedAtUtc).HasColumnName("placed_at_utc");
        builder.Property(h => h.ExpiresAtUtc).HasColumnName("expires_at_utc");
        builder.Property(h => h.ResolvedAtUtc).HasColumnName("resolved_at_utc");
        builder.Property(h => h.CaptureTransactionId).HasColumnName("capture_transaction_id").AsTransactionId();

        builder.Ignore(h => h.Amount);
        builder.Ignore(h => h.IsActive);

        // Drives the hold-expiry sweeper. Partial: only ACTIVE holds can expire.
        builder.HasIndex(h => h.ExpiresAtUtc)
            .HasDatabaseName("ix_holds_expiring")
            .HasFilter("status = 1");

        builder.HasIndex(h => new { h.AccountId, h.Status }).HasDatabaseName("ix_holds_account_status");
    }
}

/// <summary>
/// Maps <see cref="JournalEntry"/>. Note there is no UPDATE path anywhere in the application, and
/// the migration adds a database trigger that rejects UPDATE and DELETE outright.
/// </summary>
internal sealed class JournalEntryConfiguration : IEntityTypeConfiguration<JournalEntry>
{
    public void Configure(EntityTypeBuilder<JournalEntry> builder)
    {
        builder.ToTable("journal_entries");
        builder.HasKey(j => j.Id);

        builder.Property(j => j.Id).HasColumnName("id").AsJournalEntryId();
        builder.Property(j => j.TransactionId).HasColumnName("transaction_id").AsTransactionId();
        builder.Property(j => j.TransactionReference).HasColumnName("transaction_reference").HasMaxLength(64).IsRequired();
        builder.Property(j => j.Description).HasColumnName("description").HasMaxLength(500).IsRequired();
        builder.Property<string>("_currencyCode").HasColumnName("currency").HasMaxLength(3).IsFixedLength();
        builder.Property(j => j.PostingDateUtc).HasColumnName("posting_date_utc");
        builder.Property(j => j.EffectiveDateUtc).HasColumnName("effective_date_utc");
        builder.Property(j => j.ReversesJournalEntryId).HasColumnName("reverses_journal_entry_id").AsJournalEntryId();

        builder.HasMany(j => j.Lines)
            .WithOne()
            .HasForeignKey(l => l.JournalEntryId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(j => j.Lines)
            .HasField("_lines")
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Ignore(j => j.Currency);
        builder.Ignore(j => j.TotalDebits);
        builder.Ignore(j => j.TotalCredits);
        builder.Ignore(j => j.DomainEvents);

        builder.HasIndex(j => j.TransactionId).HasDatabaseName("ix_journal_transaction_id");
        builder.HasIndex(j => j.PostingDateUtc).HasDatabaseName("ix_journal_posting_date");
    }
}

internal sealed class LedgerLineConfiguration : IEntityTypeConfiguration<LedgerLine>
{
    public void Configure(EntityTypeBuilder<LedgerLine> builder)
    {
        builder.ToTable("ledger_lines");
        builder.HasKey(l => l.Id);

        builder.Property(l => l.Id).HasColumnName("id");
        builder.Property(l => l.JournalEntryId).HasColumnName("journal_entry_id").AsJournalEntryId();
        builder.Property(l => l.Sequence).HasColumnName("sequence");
        builder.Property(l => l.PostingAccountKind).HasColumnName("posting_account_kind").HasConversion<int>();
        builder.Property(l => l.PostingAccountReference).HasColumnName("posting_account_reference");
        builder.Property(l => l.Direction).HasColumnName("direction").HasConversion<int>();
        builder.Property<decimal>("_amount").HasColumnName("amount").HasColumnType("numeric(19,4)");
        builder.Property<string>("_currencyCode").HasColumnName("currency").HasMaxLength(3).IsFixedLength();

        builder.Ignore(l => l.Amount);
        builder.Ignore(l => l.PostingAccount);
        builder.Ignore(l => l.SignedForLiability);

        // THE reconciliation index. Composite on (posting account, kind) so
        // "sum every line for account X" is an index-only range scan rather than a table scan.
        builder.HasIndex(l => new { l.PostingAccountReference, l.PostingAccountKind })
            .HasDatabaseName("ix_ledger_lines_posting_account");

        builder.HasIndex(l => l.JournalEntryId).HasDatabaseName("ix_ledger_lines_journal_entry");
    }
}

internal sealed class FinancialTransactionConfiguration : IEntityTypeConfiguration<FinancialTransaction>
{
    public void Configure(EntityTypeBuilder<FinancialTransaction> builder)
    {
        builder.ToTable("financial_transactions");
        builder.HasKey(t => t.Id);

        builder.Property(t => t.Id).HasColumnName("id").AsTransactionId();
        builder.Property(t => t.Type).HasColumnName("type").HasConversion<int>();
        builder.Property(t => t.Status).HasColumnName("status").HasConversion<int>();
        builder.Property<decimal>("_amount").HasColumnName("amount").HasColumnType("numeric(19,4)");
        builder.Property<string>("_currencyCode").HasColumnName("currency").HasMaxLength(3).IsFixedLength();
        builder.Property(t => t.SourceAccountId).HasColumnName("source_account_id").AsAccountId();
        builder.Property(t => t.DestinationAccountId).HasColumnName("destination_account_id").AsAccountId();
        builder.Property(t => t.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128).IsRequired();
        builder.Property(t => t.CorrelationId).HasColumnName("correlation_id").HasMaxLength(128).IsRequired();
        builder.Property(t => t.Reference).HasColumnName("reference").HasMaxLength(64).IsRequired();
        builder.Property(t => t.ExternalReference).HasColumnName("external_reference").HasMaxLength(100);
        builder.Property(t => t.JournalEntryId).HasColumnName("journal_entry_id").AsJournalEntryId();
        builder.Property(t => t.HoldId).HasColumnName("hold_id").AsHoldId();
        builder.Property(t => t.ReversesTransactionId).HasColumnName("reverses_transaction_id").AsTransactionId();
        builder.Property(t => t.FailureCode).HasColumnName("failure_code").HasMaxLength(64);
        builder.Property(t => t.FailureDescription).HasColumnName("failure_description").HasMaxLength(500);
        builder.Property(t => t.CreatedAtUtc).HasColumnName("created_at_utc");
        builder.Property(t => t.UpdatedAtUtc).HasColumnName("updated_at_utc");
        builder.Property(t => t.CompletedAtUtc).HasColumnName("completed_at_utc");

        builder.Ignore(t => t.Amount);
        builder.Ignore(t => t.DomainEvents);

        // KEYSET PAGINATION INDEXES. (account, created_at DESC, id DESC) exactly matches the
        // ORDER BY and the WHERE tuple comparison in ListForAccountAsync, so deep pages cost the
        // same as page one. Two indexes because a transaction can appear on either side.
        builder.HasIndex(t => new { t.SourceAccountId, t.CreatedAtUtc, t.Id })
            .HasDatabaseName("ix_transactions_source_created")
            .IsDescending(false, true, true);

        builder.HasIndex(t => new { t.DestinationAccountId, t.CreatedAtUtc, t.Id })
            .HasDatabaseName("ix_transactions_destination_created")
            .IsDescending(false, true, true);

        builder.HasIndex(t => t.IdempotencyKey).HasDatabaseName("ix_transactions_idempotency_key");
        builder.HasIndex(t => t.CorrelationId).HasDatabaseName("ix_transactions_correlation_id");
    }
}

internal sealed class CustomerSnapshotConfiguration : IEntityTypeConfiguration<CustomerSnapshot>
{
    public void Configure(EntityTypeBuilder<CustomerSnapshot> builder)
    {
        builder.ToTable("customer_snapshots");
        builder.HasKey(c => c.CustomerId);
        builder.Property(c => c.CustomerId).HasColumnName("customer_id");
        builder.Property(c => c.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
        builder.Property(c => c.UpdatedAtUtc).HasColumnName("updated_at_utc");
    }
}
