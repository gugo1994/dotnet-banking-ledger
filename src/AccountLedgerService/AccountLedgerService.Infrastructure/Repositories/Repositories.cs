using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Domain.Accounts;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using AccountLedgerService.Infrastructure.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;

namespace AccountLedgerService.Infrastructure.Repositories;

/// <summary>
/// EF Core implementation of <see cref="IAccountRepository"/>.
/// </summary>
/// <remarks>
/// The interesting part is <see cref="GetForUpdateAsync(AccountId, CancellationToken)"/>: EF Core
/// has no LINQ operator for <c>FOR UPDATE</c>, so the lock is acquired with a raw statement and the
/// entity is then loaded through the change tracker. Hiding this behind a generic repository would
/// have made the most safety-critical line in the service invisible.
/// </remarks>
public sealed class AccountRepository(LedgerDbContext context) : IAccountRepository
{
    public Task<BankAccount?> FindAsync(AccountId accountId, CancellationToken cancellationToken) =>
        context.Accounts
            .Include(a => a.Holds)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);

    public async Task<BankAccount?> GetForUpdateAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        // Take the row lock first. Any concurrent transaction that reaches this line for the same
        // account blocks here until we commit or roll back.
        var locked = await context.Database
            .SqlQuery<Guid>($"SELECT id FROM accounts WHERE id = {accountId.Value} FOR UPDATE")
            .ToListAsync(cancellationToken);

        if (locked.Count == 0)
        {
            return null;
        }

        // The lock is held by the transaction, so this read sees the freshest committed state.
        return await context.Accounts
            .Include(a => a.Holds)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
    }

    public async Task<IReadOnlyList<BankAccount>> GetForUpdateAsync(
        IReadOnlyCollection<AccountId> accountIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(accountIds);

        // DEADLOCK AVOIDANCE: always lock in ascending id order. Two transfers in opposite
        // directions then queue behind the same first row instead of each holding what the other
        // wants. ORDER BY inside the locking statement is what guarantees it.
        var ordered = accountIds.Select(a => a.Value).OrderBy(v => v).ToArray();

        _ = await context.Database
            .SqlQuery<Guid>($"SELECT id FROM accounts WHERE id = ANY({ordered}) ORDER BY id FOR UPDATE")
            .ToListAsync(cancellationToken);

        // Filter on the STRONGLY TYPED id, not on `a.Id.Value`. EF Core translates
        // `list.Contains(a.Id)` through the AccountId value converter; reaching inside the struct
        // with `.Value` produces an expression the provider cannot translate at all.
        var ids = accountIds.ToArray();
        return await context.Accounts
            .Include(a => a.Holds)
            .AsSplitQuery()
            .Where(a => ids.Contains(a.Id))
            .ToListAsync(cancellationToken);
    }

    public Task<BankAccount?> FindByAccountNumberAsync(string accountNumber, CancellationToken cancellationToken) =>
        context.Accounts
            .Include(a => a.Holds)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => EF.Property<string>(a, "_accountNumber") == accountNumber, cancellationToken);

    public async Task<IReadOnlyList<BankAccount>> ListByCustomerAsync(
        CustomerId customerId, CancellationToken cancellationToken) =>
        await context.Accounts
            .Include(a => a.Holds)
            .AsSplitQuery()
            .Where(a => a.CustomerId == customerId)
            .OrderBy(a => a.OpenedAtUtc)
            .ToListAsync(cancellationToken);

    public void Add(BankAccount account) => context.Accounts.Add(account);

    public async Task<long> NextAccountSerialAsync(CancellationToken cancellationToken)
    {
        var result = await context.Database
            .SqlQuery<long>($"SELECT nextval('account_number_serial')")
            .ToListAsync(cancellationToken);

        return result[0];
    }
}

public sealed class JournalRepository(LedgerDbContext context) : IJournalRepository
{
    public void Add(JournalEntry entry) => context.JournalEntries.Add(entry);

    public Task<JournalEntry?> FindAsync(JournalEntryId id, CancellationToken cancellationToken) =>
        context.JournalEntries.Include(j => j.Lines).FirstOrDefaultAsync(j => j.Id == id, cancellationToken);

    /// <summary>
    /// Re-derives an account's balance from the immutable ledger.
    /// </summary>
    /// <remarks>
    /// A customer deposit account is a LIABILITY, so credits increase it and debits decrease it.
    /// This is the number the materialised <c>ledger_balance</c> column is checked against, and it
    /// is computed in the database (SUM with a CASE) rather than by pulling rows into memory.
    /// </remarks>
    public async Task<decimal> SumPostedBalanceAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        var sums = await context.LedgerLines
            .Where(l => l.PostingAccountReference == accountId.Value
                     && l.PostingAccountKind == PostingAccountKind.CustomerDeposit)
            .GroupBy(l => l.Direction)
            .Select(g => new { Direction = g.Key, Total = g.Sum(l => EF.Property<decimal>(l, "_amount")) })
            .ToListAsync(cancellationToken);

        var credits = sums.FirstOrDefault(s => s.Direction == PostingDirection.Credit)?.Total ?? 0m;
        var debits = sums.FirstOrDefault(s => s.Direction == PostingDirection.Debit)?.Total ?? 0m;
        return credits - debits;
    }
}

public sealed class TransactionRepository(LedgerDbContext context) : ITransactionRepository
{
    public void Add(FinancialTransaction transaction) => context.Transactions.Add(transaction);

    public Task<FinancialTransaction?> FindAsync(TransactionId id, CancellationToken cancellationToken) =>
        context.Transactions.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

    public Task<FinancialTransaction?> FindByIdempotencyKeyAsync(string key, CancellationToken cancellationToken) =>
        context.Transactions
            .OrderByDescending(t => t.CreatedAtUtc)
            .FirstOrDefaultAsync(t => t.IdempotencyKey == key, cancellationToken);

    /// <summary>
    /// KEYSET pagination over a statement.
    /// </summary>
    /// <remarks>
    /// <para>The cursor is the <c>(created_at, id)</c> of the last row returned, and the filter is a
    /// tuple comparison against it. Compare with <c>OFFSET 50000</c>, which makes PostgreSQL read
    /// and throw away 50 000 rows on every page. Cost here is constant with depth.</para>
    /// <para><c>id</c> is in the key because two transactions can share a timestamp; without it a
    /// row on the boundary would be skipped or repeated.</para>
    /// <para>N+1 pitfall avoided: one query returns the page, and the "is there more" answer comes
    /// from fetching PageSize + 1 rows rather than from a second COUNT query.</para>
    /// </remarks>
    public async Task<Page<FinancialTransaction>> ListForAccountAsync(
        AccountId accountId, PageRequest page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);

        var query = context.Transactions
            .Where(t => t.SourceAccountId == accountId || t.DestinationAccountId == accountId);

        if (page.Cursor is { } cursor)
        {
            query = query.Where(t =>
                t.CreatedAtUtc < cursor.CreatedAtUtc ||
                (t.CreatedAtUtc == cursor.CreatedAtUtc && t.Id.Value.CompareTo(cursor.Id) < 0));
        }

        var rows = await query
            .OrderByDescending(t => t.CreatedAtUtc)
            .ThenByDescending(t => t.Id)
            .Take(page.PageSize + 1)   // one extra row answers "is there another page"
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (rows.Count > page.PageSize)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = new PageCursor(last.CreatedAtUtc, last.Id.Value).Encode();
        }

        return new Page<FinancialTransaction>(rows, nextCursor);
    }
}
