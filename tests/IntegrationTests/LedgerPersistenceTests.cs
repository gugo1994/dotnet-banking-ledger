using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Domain.Accounts;
using AccountLedgerService.Domain.Exceptions;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using Banking.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace IntegrationTests;

/// <summary>
/// Behaviour that only a real PostgreSQL can demonstrate: row locks, unique-index races,
/// triggers, CHECK constraints and numeric scale.
/// </summary>
[Collection(PostgresCollection.Name)]
public sealed class LedgerPersistenceTests(PostgresFixture fixture)
{
    private void SkipIfNoDocker() => Assert.SkipWhen(!fixture.IsAvailable, fixture.SkipReason ?? "Docker unavailable");

    private static BankAccount NewAccount(Currency? currency = null, decimal overdraft = 0m) =>
        BankAccount.Open(
            CustomerId.New(),
            AccountNumber.Generate("AM", Random.Shared.NextInt64(1, 999_999_999_999)),
            currency ?? Currency.Usd,
            overdraft > 0 ? OverdraftPolicy.Of(overdraft) : OverdraftPolicy.None,
            lowBalanceThreshold: 0m,
            DateTime.UtcNow);

    private static FinancialTransaction NewTransaction(TransactionType type, Money amount, AccountId? source, AccountId? destination) =>
        FinancialTransaction.Start(type, amount, source, destination,
            Guid.NewGuid().ToString("N"), "itest", TransactionReference.For(type, DateTime.UtcNow),
            null, DateTime.UtcNow);

    /// <summary>Creates an active, funded account and returns its id.</summary>
    private async Task<AccountId> SeedFundedAccountAsync(decimal opening, decimal overdraft = 0m)
    {
        var (context, accounts, journal, transactions, unitOfWork) = fixture.CreateStack();
        await using var _ = context;

        var account = NewAccount(overdraft: overdraft);
        account.Activate("test", DateTime.UtcNow);
        accounts.Add(account);
        await unitOfWork.SaveChangesAsync(TestContext.Current.CancellationToken);

        if (opening > 0m)
        {
            var money = Money.Create(opening, Currency.Usd);
            var transaction = NewTransaction(TransactionType.Deposit, money, null, account.Id);
            transaction.MarkProcessing(DateTime.UtcNow);
            var posting = TransactionPosting.Deposit(account, transaction, money, DateTime.UtcNow);
            transaction.MarkCompleted(posting.JournalEntry.Id, DateTime.UtcNow);
            journal.Add(posting.JournalEntry);
            transactions.Add(transaction);
            account.ClearDomainEvents();
            await unitOfWork.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        return account.Id;
    }

    [Fact]
    public async Task EF_mappings_round_trip_an_account_through_a_real_database()
    {
        SkipIfNoDocker();
        var accountId = await SeedFundedAccountAsync(1234.56m, overdraft: 500m);

        await using var context = fixture.CreateContext();
        var reloaded = await context.Accounts.Include(a => a.Holds)
            .SingleAsync(a => a.Id == accountId, TestContext.Current.CancellationToken);

        // Balance survives the numeric(19,4) round trip and normalises back to 2 dp.
        Assert.Equal(Money.Create(1234.56m, Currency.Usd), reloaded.LedgerBalance);
        Assert.Equal(500m, reloaded.OverdraftPolicy.Limit);
        Assert.Equal(AccountStatus.Active, reloaded.Status);
        Assert.NotEqual(0u, reloaded.Version); // xmin populated by PostgreSQL
    }

    [Fact]
    public async Task Two_concurrent_withdrawals_cannot_together_exceed_the_balance()
    {
        SkipIfNoDocker();
        var accountId = await SeedFundedAccountAsync(100m);

        // Both tasks try to take 80 from a balance of 100. Exactly one must win.
        var results = await Task.WhenAll(
            TryWithdrawAsync(accountId, 80m),
            TryWithdrawAsync(accountId, 80m));

        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(1, results.Count(r => !r));

        await using var context = fixture.CreateContext();
        var account = await context.Accounts.SingleAsync(a => a.Id == accountId, TestContext.Current.CancellationToken);
        Assert.Equal(Money.Create(20m, Currency.Usd), account.LedgerBalance);
        Assert.False(account.LedgerBalance.IsNegative);
    }

    [Fact]
    public async Task Ten_concurrent_withdrawals_settle_to_exactly_the_right_balance()
    {
        SkipIfNoDocker();
        var accountId = await SeedFundedAccountAsync(700m);

        var results = await Task.WhenAll(
            Enumerable.Range(0, 10).Select(_ => TryWithdrawAsync(accountId, 100m)));

        Assert.Equal(7, results.Count(r => r));

        await using var context = fixture.CreateContext();
        var account = await context.Accounts.SingleAsync(a => a.Id == accountId, TestContext.Current.CancellationToken);
        Assert.True(account.LedgerBalance.IsZero);
    }

    /// <summary>Performs one withdrawal in its own connection/transaction. True when it succeeded.</summary>
    private async Task<bool> TryWithdrawAsync(AccountId accountId, decimal amount)
    {
        var (context, accounts, journal, transactions, unitOfWork) = fixture.CreateStack();
        await using var _ = context;

        try
        {
            return await PostgresFixture.RetryPolicy.ExecuteAsync("itest_withdraw", async ct =>
            {
                await using var transaction = await unitOfWork.BeginTransactionAsync(ct);

                // FOR UPDATE: the second caller blocks here until the first commits, then sees
                // the DECREASED balance and correctly refuses.
                var account = await accounts.GetForUpdateAsync(accountId, ct)
                              ?? throw new AccountNotFoundException(accountId);

                var money = Money.Create(amount, Currency.Usd);
                var financial = NewTransaction(TransactionType.Withdrawal, money, account.Id, null);
                financial.MarkProcessing(DateTime.UtcNow);

                var posting = TransactionPosting.Withdraw(account, financial, money, DateTime.UtcNow);
                financial.MarkCompleted(posting.JournalEntry.Id, DateTime.UtcNow);
                journal.Add(posting.JournalEntry);
                transactions.Add(financial);
                account.ClearDomainEvents();

                await unitOfWork.SaveChangesAsync(ct);
                await unitOfWork.CommitAsync(ct);
                return true;
            }, TestContext.Current.CancellationToken);
        }
        catch (InsufficientFundsException)
        {
            return false;
        }
    }

    [Fact]
    public async Task A_rolled_back_transaction_leaves_no_trace_in_the_change_tracker()
    {
        SkipIfNoDocker();
        var accountId = await SeedFundedAccountAsync(100m);

        // REGRESSION TEST for a real defect found while running the service by hand.
        // Rolling back the DATABASE transaction does not roll back the CHANGE TRACKER. A later
        // SaveChanges on the same context used to flush the orphaned in-memory balance change,
        // producing an account balance with no ledger lines behind it - money from nothing.
        var (context, accounts, _, _, unitOfWork) = fixture.CreateStack();
        await using var _disposable = context;

        await using (var transaction = await unitOfWork.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            var account = await accounts.GetForUpdateAsync(accountId, TestContext.Current.CancellationToken);
            var money = Money.Create(1_000_000m, Currency.Usd);
            var financial = NewTransaction(TransactionType.Withdrawal, money, accountId, null);
            financial.MarkProcessing(DateTime.UtcNow);

            Assert.Throws<InsufficientFundsException>(
                () => TransactionPosting.Withdraw(account!, financial, money, DateTime.UtcNow));

            // Never committed -> disposing rolls back AND clears the tracker.
        }

        // The dangerous moment: an unrelated SaveChanges after the failed unit of work.
        await unitOfWork.SaveChangesAsync(TestContext.Current.CancellationToken);

        await using var verification = fixture.CreateContext();
        var reloaded = await verification.Accounts.SingleAsync(a => a.Id == accountId, TestContext.Current.CancellationToken);
        Assert.Equal(Money.Create(100m, Currency.Usd), reloaded.LedgerBalance);

        var lineCount = await verification.LedgerLines
            .CountAsync(l => l.PostingAccountReference == accountId.Value, TestContext.Current.CancellationToken);
        Assert.Equal(1, lineCount); // only the opening deposit
    }

    [Fact]
    public async Task Statement_pagination_can_actually_serve_page_two()
    {
        SkipIfNoDocker();

        // REGRESSION. The keyset filter used to be written in LINQ as
        //   t.CreatedAtUtc == cursor.CreatedAtUtc && t.Id.Value.CompareTo(cursor.Id) < 0
        // which EF Core cannot translate, because Id goes through a value converter. It compiled,
        // page one worked, and the endpoint only threw when a client followed nextCursor - so the
        // original tests, which never asked for a second page, never caught it.
        var accountId = await SeedFundedAccountAsync(1000m);

        var (context, accounts, journal, transactions, unitOfWork) = fixture.CreateStack();
        await using var _ = context;

        // Seven withdrawals + the opening deposit = eight statement lines.
        for (var i = 0; i < 7; i++)
        {
            await using var transaction = await unitOfWork.BeginTransactionAsync(TestContext.Current.CancellationToken);
            var account = await accounts.GetForUpdateAsync(accountId, TestContext.Current.CancellationToken);
            var money = Money.Create(10m, Currency.Usd);
            var financial = NewTransaction(TransactionType.Withdrawal, money, accountId, null);
            financial.MarkProcessing(DateTime.UtcNow);
            var posting = TransactionPosting.Withdraw(account!, financial, money, DateTime.UtcNow);
            financial.MarkCompleted(posting.JournalEntry.Id, DateTime.UtcNow);
            journal.Add(posting.JournalEntry);
            transactions.Add(financial);
            account!.ClearDomainEvents();
            await unitOfWork.SaveChangesAsync(TestContext.Current.CancellationToken);
            await unitOfWork.CommitAsync(TestContext.Current.CancellationToken);
        }

        var repository = new AccountLedgerService.Infrastructure.Repositories.TransactionRepository(context);

        var first = await repository.ListForAccountAsync(
            accountId, PageRequest.Create(3, null), TestContext.Current.CancellationToken);
        Assert.Equal(3, first.Items.Count);
        Assert.True(first.HasMore);

        // The line that used to throw.
        var second = await repository.ListForAccountAsync(
            accountId, PageRequest.Create(3, first.NextCursor), TestContext.Current.CancellationToken);
        Assert.Equal(3, second.Items.Count);

        var third = await repository.ListForAccountAsync(
            accountId, PageRequest.Create(3, second.NextCursor), TestContext.Current.CancellationToken);
        Assert.Equal(2, third.Items.Count);
        Assert.False(third.HasMore);

        // Newest first, no overlap, nothing skipped: 8 distinct rows across 3 pages.
        var all = first.Items.Concat(second.Items).Concat(third.Items).ToList();
        Assert.Equal(8, all.Select(t => t.Id).Distinct().Count());
        Assert.Equal(all.OrderByDescending(t => t.CreatedAtUtc).Select(t => t.Id), all.Select(t => t.Id));
    }

    [Fact]
    public async Task The_database_refuses_to_update_or_delete_a_posted_ledger_line()
    {
        SkipIfNoDocker();
        var accountId = await SeedFundedAccountAsync(50m);

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        // Bypasses the application entirely - this is what an incident-response psql session,
        // or a compromised credential, would try.
        await using var update = new NpgsqlCommand(
            "UPDATE ledger_lines SET amount = 999999 WHERE posting_account_reference = @id", connection);
        update.Parameters.AddWithValue("id", accountId.Value);

        var updateError = await Assert.ThrowsAsync<PostgresException>(
            () => update.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        Assert.Contains("append-only", updateError.MessageText, StringComparison.OrdinalIgnoreCase);

        await using var delete = new NpgsqlCommand(
            "DELETE FROM ledger_lines WHERE posting_account_reference = @id", connection);
        delete.Parameters.AddWithValue("id", accountId.Value);

        await Assert.ThrowsAsync<PostgresException>(
            () => delete.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task The_unique_index_is_what_makes_idempotency_keys_safe_under_concurrency()
    {
        SkipIfNoDocker();

        // Two racing requests both try to reserve the same key. The unique index - not an
        // application-level check-then-insert - is what guarantees exactly one wins.
        const string endpoint = "POST /api/v1/accounts/{accountId}/withdrawals";
        var key = Guid.NewGuid().ToString("N");

        async Task<bool> TryReserveAsync()
        {
            await using var context = fixture.CreateContext();
            context.IdempotencyRecords.Add(new IdempotencyRecord(
                key, endpoint, "hash", "itest", DateTime.UtcNow, TimeSpan.FromHours(24)));
            try
            {
                await context.SaveChangesAsync(TestContext.Current.CancellationToken);
                return true;
            }
            catch (DbUpdateException ex) when (TransactionRetryPolicy.IsUniqueViolation(ex))
            {
                return false;
            }
        }

        var outcomes = await Task.WhenAll(TryReserveAsync(), TryReserveAsync(), TryReserveAsync());

        Assert.Equal(1, outcomes.Count(o => o));
    }

    [Fact]
    public async Task The_inbox_makes_a_duplicate_event_a_no_op()
    {
        SkipIfNoDocker();
        var eventId = Guid.CreateVersion7();
        var sideEffects = 0;

        async Task<bool> DeliverAsync()
        {
            await using var context = fixture.CreateContext();
            var runner = new InboxTransactionRunner<AccountLedgerService.Infrastructure.Persistence.LedgerDbContext>(
                context, Microsoft.Extensions.Logging.Abstractions.NullLogger<
                    InboxTransactionRunner<AccountLedgerService.Infrastructure.Persistence.LedgerDbContext>>.Instance);

            return await runner.RunOnceAsync(eventId, "bank.money.deposited", "itest-consumer",
                ct =>
                {
                    Interlocked.Increment(ref sideEffects);
                    return Task.CompletedTask;
                },
                TestContext.Current.CancellationToken);
        }

        Assert.True(await DeliverAsync());   // first delivery: executed
        Assert.False(await DeliverAsync());  // redelivery: skipped
        Assert.False(await DeliverAsync());

        Assert.Equal(1, sideEffects);
    }

    [Fact]
    public async Task Check_constraints_reject_a_negative_ledger_line_even_from_raw_sql()
    {
        SkipIfNoDocker();

        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO journal_entries (id, transaction_id, transaction_reference, description, currency, posting_date_utc, effective_date_utc)
            VALUES (gen_random_uuid(), gen_random_uuid(), 'BAD-1', 'bad', 'USD', now(), now());
            """, connection);
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);

        await using var badLine = new NpgsqlCommand("""
            INSERT INTO ledger_lines (id, journal_entry_id, sequence, posting_account_kind, posting_account_reference, direction, amount, currency)
            SELECT gen_random_uuid(), id, 0, 1, gen_random_uuid(), 1, -5, 'USD' FROM journal_entries WHERE transaction_reference = 'BAD-1';
            """, connection);

        var error = await Assert.ThrowsAsync<PostgresException>(
            () => badLine.ExecuteNonQueryAsync(TestContext.Current.CancellationToken));
        Assert.Equal("23514", error.SqlState); // check_violation
    }
}
