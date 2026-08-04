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
    /// KEYSET pagination over a statement, newest first.
    /// </summary>
    /// <remarks>
    /// <para>The cursor is the <c>(created_at, id)</c> of the last row returned, and the filter is a
    /// PostgreSQL ROW-VALUE COMPARISON against it: <c>(created_at_utc, id) &lt; (@ts, @id)</c>.
    /// Compare with <c>OFFSET 50000</c>, which makes PostgreSQL read and throw away 50 000 rows on
    /// every page. Cost here is constant with depth, and — unlike offset — pages cannot skip or
    /// repeat rows when new transactions arrive between them, which for a statement is a
    /// correctness issue rather than a nicety.</para>
    ///
    /// <para><c>id</c> is in the key because two transactions can share a timestamp; without it a
    /// row on the boundary would be skipped or repeated.</para>
    ///
    /// <para><b>Why raw SQL and not LINQ.</b> The obvious LINQ spelling,
    /// <c>t.CreatedAtUtc == cursor.CreatedAtUtc &amp;&amp; t.Id.Value.CompareTo(cursor.Id) &lt; 0</c>,
    /// compiles and then throws at query time: <c>Id</c> goes through a value converter, so the
    /// provider cannot translate <c>.Value.CompareTo(...)</c> into SQL. Page one worked, so the
    /// endpoint looked healthy until a client followed <c>nextCursor</c>. Regression test:
    /// <c>Statement_pagination_can_actually_serve_page_two</c>.</para>
    ///
    /// <para>N+1 pitfall avoided: one query returns the page, and "is there more" comes from
    /// fetching PageSize + 1 rows rather than from a second COUNT.</para>
    /// </remarks>
    public async Task<Page<FinancialTransaction>> ListForAccountAsync(
        AccountId accountId, PageRequest page, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);

        var limit = page.PageSize + 1;
        var id = accountId.Value;

        // FromSql interpolation holes become real query parameters, not concatenated text.
        var query = page.Cursor is { } cursor
            ? context.Transactions.FromSql($"""
                SELECT * FROM financial_transactions
                WHERE (source_account_id = {id} OR destination_account_id = {id})
                  AND (created_at_utc, id) < ({cursor.CreatedAtUtc}, {cursor.Id})
                ORDER BY created_at_utc DESC, id DESC
                LIMIT {limit}
                """)
            : context.Transactions.FromSql($"""
                SELECT * FROM financial_transactions
                WHERE (source_account_id = {id} OR destination_account_id = {id})
                ORDER BY created_at_utc DESC, id DESC
                LIMIT {limit}
                """);

        var rows = await query.AsNoTracking().ToListAsync(cancellationToken);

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
