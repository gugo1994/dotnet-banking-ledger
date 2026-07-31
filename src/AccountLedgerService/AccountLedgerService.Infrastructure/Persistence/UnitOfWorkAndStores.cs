using System.Text.Json;
using AccountLedgerService.Application.Abstractions;
using Banking.Persistence;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace AccountLedgerService.Infrastructure.Persistence;

/// <summary>EF Core transaction boundary. One instance per request (scoped).</summary>
public sealed class LedgerUnitOfWork(LedgerDbContext context) : IUnitOfWork
{
    private IDbContextTransaction? _transaction;
    private bool _committed;

    public async Task<IAsyncDisposable> BeginTransactionAsync(CancellationToken cancellationToken)
    {
        // Read Committed - PostgreSQL's default. Higher isolation is NOT the answer here: the
        // explicit SELECT ... FOR UPDATE in the repository gives precise, predictable locking
        // without the serialization-failure retry storms that Serializable produces under load.
        // See docs/09-concurrency.md for the full comparison.
        _committed = false;
        _transaction = await context.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted, cancellationToken);

        return new TransactionScope(this);
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);

    public async Task CommitAsync(CancellationToken cancellationToken)
    {
        if (_transaction is not null)
        {
            await _transaction.CommitAsync(cancellationToken);
            _committed = true;
        }
    }

    private async ValueTask DisposeTransactionAsync()
    {
        if (_transaction is null)
        {
            return;
        }

        var wasCommitted = _committed;

        // Disposing an uncommitted transaction rolls it back. That is the safety net for every
        // exception path in the handlers.
        await _transaction.DisposeAsync();
        _transaction = null;
        _committed = false;

        if (!wasCommitted)
        {
            // CRITICAL, AND EASY TO MISS.
            //
            // Rolling back the DATABASE transaction does not roll back the CHANGE TRACKER. The
            // aggregate that was mutated in memory before the failure is still tracked as
            // Modified. Any later SaveChangesAsync on this same context - the idempotency
            // bookkeeping, a compensating write, a second handler - would flush those orphaned
            // mutations OUTSIDE the transaction that was supposed to contain them.
            //
            // Observed live during development: a deposit failed after the balance had been
            // incremented in memory, the transaction rolled back, and a subsequent SaveChanges
            // persisted a balance of 1000.00 with NO ledger lines behind it. Money created from
            // nothing, and the reconciliation job is what caught it.
            //
            // Clearing the tracker makes the rollback total: the context forgets everything the
            // failed unit of work touched. Regression test: LedgerConcurrencyTests
            // "a_rolled_back_transaction_leaves_no_trace_in_the_change_tracker".
            context.ChangeTracker.Clear();
        }
    }

    /// <summary>
    /// Handle returned by <see cref="BeginTransactionAsync"/> so handlers can write
    /// <c>await using var tx = ...</c> without referencing EF Core types.
    /// </summary>
    private sealed class TransactionScope(LedgerUnitOfWork owner) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => owner.DisposeTransactionAsync();
    }
}

/// <summary>Adapts the infrastructure retry policy to the Application-layer port.</summary>
public sealed class RetryPolicyAdapter(TransactionRetryPolicy inner) : ITransactionRetryPolicy
{
    public Task<T> ExecuteAsync<T>(
        string operationName, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken) =>
        inner.ExecuteAsync(operationName, action, cancellationToken);
}

/// <summary>Local customer projection, maintained by the CustomerCreated/Updated consumer.</summary>
public sealed class CustomerDirectory(LedgerDbContext context) : ICustomerDirectory
{
    public Task<bool> ExistsAndIsActiveAsync(CustomerId customerId, CancellationToken cancellationToken) =>
        context.CustomerSnapshots.AnyAsync(
            c => c.CustomerId == customerId.Value && c.Status == "Active", cancellationToken);

    public async Task UpsertAsync(
        CustomerId customerId, string status, DateTime updatedAtUtc, CancellationToken cancellationToken)
    {
        var existing = await context.CustomerSnapshots
            .FirstOrDefaultAsync(c => c.CustomerId == customerId.Value, cancellationToken);

        if (existing is null)
        {
            context.CustomerSnapshots.Add(new CustomerSnapshot(customerId.Value, status, updatedAtUtc));
            return;
        }

        // Out-of-order delivery is normal with Kafka retries: ignore an update that is older than
        // what we already have, or a "Created" arriving after a "Suspended".
        if (existing.UpdatedAtUtc <= updatedAtUtc)
        {
            existing.Update(status, updatedAtUtc);
        }
    }
}

/// <summary>
/// Idempotency storage over the ledger database.
/// </summary>
/// <remarks>
/// <para>Idempotency bookkeeping deliberately commits OUTSIDE the business transaction: the
/// reservation must survive a rolled-back request, otherwise a failed operation would leave its
/// key free and a retry would re-execute instead of replaying the failure.</para>
/// <para>Which is exactly why it owns a SEPARATE DbContext, created per call from
/// <see cref="IDbContextFactory{TContext}"/>. Sharing the request's context would let its
/// SaveChanges flush whatever the failed business transaction had left in the change tracker -
/// a defect that produced a balance with no ledger lines behind it during development.</para>
/// </remarks>
public sealed class IdempotencyStore(
    IDbContextFactory<LedgerDbContext> contextFactory,
    IClock clock,
    ILogger<IdempotencyStore> logger) : IIdempotencyStore
{
    private static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    public async Task<IdempotencyOutcome> BeginAsync(
        string endpoint, string key, string requestHash, string correlationId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);

        var existing = await context.IdempotencyRecords
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Endpoint == endpoint && r.IdempotencyKey == key, cancellationToken);

        if (existing is not null)
        {
            return Evaluate(existing, key, requestHash);
        }

        var record = new IdempotencyRecord(key, endpoint, requestHash, correlationId, clock.UtcNow, Retention);
        context.IdempotencyRecords.Add(record);

        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return new IdempotencyOutcome(IsReplay: false, IsInProgress: false, null, null);
        }
        catch (DbUpdateException ex) when (TransactionRetryPolicy.IsUniqueViolation(ex))
        {
            // Lost the INSERT race with a concurrent identical request. The unique index - not the
            // SELECT above - is what actually enforces uniqueness.
            context.Entry(record).State = EntityState.Detached;

            var winner = await context.IdempotencyRecords
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.Endpoint == endpoint && r.IdempotencyKey == key, cancellationToken);

            logger.LogInformation("Concurrent duplicate for {Endpoint} key {Key}", endpoint, key);
            return winner is null
                ? new IdempotencyOutcome(false, true, null, null)
                : Evaluate(winner, key, requestHash);
        }
    }

    private static IdempotencyOutcome Evaluate(IdempotencyRecord existing, string key, string requestHash)
    {
        // Same key, different body: a client bug. Replaying the stored response would answer the
        // wrong question, so this is a hard conflict.
        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
        {
            throw new Domain.Exceptions.DuplicateIdempotencyKeyException(key);
        }

        return existing.Status switch
        {
            IdempotencyStatus.InProgress => new IdempotencyOutcome(false, true, null, null),
            _ => new IdempotencyOutcome(true, false, existing.ResponseStatusCode, existing.ResponseBody),
        };
    }

    public Task CompleteAsync(
        string endpoint, string key, int statusCode, string responseBody, Guid? resourceId, CancellationToken cancellationToken) =>
        FinaliseAsync(endpoint, key, r => r.Complete(statusCode, EnsureJson(responseBody), resourceId, clock.UtcNow), cancellationToken);

    public Task FailAsync(
        string endpoint, string key, int statusCode, string responseBody, CancellationToken cancellationToken) =>
        FinaliseAsync(endpoint, key, r => r.Fail(statusCode, EnsureJson(responseBody), clock.UtcNow), cancellationToken);

    private async Task FinaliseAsync(
        string endpoint, string key, Action<IdempotencyRecord> apply, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);

        var record = await context.IdempotencyRecords
            .FirstOrDefaultAsync(r => r.Endpoint == endpoint && r.IdempotencyKey == key, cancellationToken);

        if (record is null)
        {
            return;
        }

        apply(record);
        await context.SaveChangesAsync(cancellationToken);
    }

    /// <summary>The response column is <c>jsonb</c>: a non-JSON value would be rejected by PostgreSQL.</summary>
    private static string EnsureJson(string candidate)
    {
        try
        {
            using var _ = JsonDocument.Parse(candidate);
            return candidate;
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(new { message = candidate });
        }
    }
}
