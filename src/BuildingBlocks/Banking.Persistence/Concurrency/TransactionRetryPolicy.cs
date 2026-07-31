using Banking.Observability;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Banking.Persistence;

/// <summary>PostgreSQL SQLSTATE codes this system reacts to specifically.</summary>
public static class PostgresErrorCodes
{
    /// <summary>40001 serialization_failure. Safe to retry: nothing was committed.</summary>
    public const string SerializationFailure = "40001";

    /// <summary>40P01 deadlock_detected. PostgreSQL already killed one victim; retry it.</summary>
    public const string DeadlockDetected = "40P01";

    /// <summary>23505 unique_violation. Used to detect an idempotency-key or inbox race.</summary>
    public const string UniqueViolation = "23505";

    /// <summary>23503 foreign_key_violation.</summary>
    public const string ForeignKeyViolation = "23503";

    /// <summary>55P03 lock_not_available - raised by SELECT ... FOR UPDATE NOWAIT.</summary>
    public const string LockNotAvailable = "55P03";
}

/// <summary>
/// Retries a database transaction that failed for a genuinely transient reason.
/// </summary>
/// <remarks>
/// <para><b>Which failures are retryable, and why only these.</b> A serialization failure (40001)
/// or a deadlock (40P01) means PostgreSQL aborted the transaction to preserve correctness -
/// nothing was written, and running it again against fresh data is both safe and likely to
/// succeed. A unique violation or a business rule failure is NOT transient: retrying produces the
/// same result and just burns capacity.</para>
///
/// <para><b>Why the delegate takes a CancellationToken and returns a Task&lt;T&gt;.</b> The whole
/// unit of work - open transaction, read, mutate, write outbox, commit - must be re-executed from
/// scratch. Retrying only the commit would re-commit stale data read under the old snapshot.</para>
///
/// <para><b>Bounded, with jittered backoff.</b> Unbounded retries turn a lock convoy into an
/// outage. After the budget is spent the caller gets <see cref="ConcurrencyConflictException"/>
/// -> HTTP 409, and can safely retry with the same Idempotency-Key.</para>
/// </remarks>
public sealed class TransactionRetryPolicy(ILogger<TransactionRetryPolicy> logger)
{
    private const int DefaultMaxAttempts = 5;
    private const int BaseDelayMilliseconds = 25;

    public Task<T> ExecuteAsync<T>(
        string operationName,
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken,
        int maxAttempts = DefaultMaxAttempts) =>
        ExecuteCoreAsync(operationName, action, maxAttempts, cancellationToken);

    public async Task ExecuteAsync(
        string operationName,
        Func<CancellationToken, Task> action,
        CancellationToken cancellationToken,
        int maxAttempts = DefaultMaxAttempts)
    {
        ArgumentNullException.ThrowIfNull(action);
        await ExecuteCoreAsync<object?>(operationName, async ct =>
        {
            await action(ct);
            return null;
        }, maxAttempts, cancellationToken);
    }

    private async Task<T> ExecuteCoreAsync<T>(
        string operationName,
        Func<CancellationToken, Task<T>> action,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(action);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action(cancellationToken);
            }
            catch (Exception ex) when (IsRetryable(ex) && attempt < maxAttempts)
            {
                BankingTelemetry.TransactionRetries.Add(1,
                    new KeyValuePair<string, object?>("operation", operationName),
                    new KeyValuePair<string, object?>("reason", ReasonOf(ex)));

                logger.LogWarning(ex,
                    "{Operation} hit {Reason} on attempt {Attempt}/{Max}; retrying",
                    operationName, ReasonOf(ex), attempt, maxAttempts);

                // Full jitter: without it, the two transactions that just deadlocked wake at the
                // same instant and deadlock again.
                var delay = TimeSpan.FromMilliseconds(
                    Random.Shared.Next(BaseDelayMilliseconds, BaseDelayMilliseconds * (1 << attempt)));
                await Task.Delay(delay, cancellationToken);
            }
            catch (Exception ex) when (IsRetryable(ex))
            {
                logger.LogError(ex, "{Operation} exhausted {Max} attempts", operationName, maxAttempts);
                throw new ConcurrencyConflictException(
                    operationName,
                    $"The operation could not complete after {maxAttempts} attempts because of " +
                    "concurrent activity on the same accounts. Retry with the same Idempotency-Key.");
            }
        }
    }

    /// <summary>True for serialization failures, deadlocks, and lost optimistic-concurrency races.</summary>
    public static bool IsRetryable(Exception exception) => exception switch
    {
        // EF Core's optimistic concurrency loss: xmin changed under us. Re-read and retry.
        DbUpdateConcurrencyException => true,
        PostgresException pg => pg.SqlState is PostgresErrorCodes.SerializationFailure
                                            or PostgresErrorCodes.DeadlockDetected,
        DbUpdateException { InnerException: PostgresException inner } =>
            inner.SqlState is PostgresErrorCodes.SerializationFailure
                           or PostgresErrorCodes.DeadlockDetected,
        _ => false,
    };

    /// <summary>True when the failure is a unique-index violation (idempotency / inbox race).</summary>
    public static bool IsUniqueViolation(Exception exception) => exception switch
    {
        PostgresException pg => pg.SqlState == PostgresErrorCodes.UniqueViolation,
        DbUpdateException { InnerException: PostgresException inner } =>
            inner.SqlState == PostgresErrorCodes.UniqueViolation,
        _ => false,
    };

    private static string ReasonOf(Exception exception) => exception switch
    {
        DbUpdateConcurrencyException => "optimistic_concurrency",
        PostgresException pg => pg.SqlState,
        DbUpdateException { InnerException: PostgresException inner } => inner.SqlState,
        _ => "unknown",
    };
}
