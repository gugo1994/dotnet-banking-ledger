using Banking.Kafka;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Banking.Persistence;

/// <summary>
/// Runs a consumer's side effect and its inbox row in ONE local database transaction.
/// </summary>
/// <remarks>
/// <para><b>The ordering matters.</b> Insert the inbox row FIRST, then run the handler, then
/// commit. Inserting first means a concurrent duplicate hits the unique index immediately instead
/// of after doing all the work.</para>
///
/// <para><b>Why a pre-check AND a unique index.</b> The <c>AnyAsync</c> is a cheap fast path for the
/// common case. It is not sufficient on its own: two consumer instances can both pass the check
/// before either inserts. The unique index is what actually guarantees correctness; the check just
/// avoids paying for a rolled-back transaction most of the time. Anyone who ships only the check
/// has a bug that appears exactly once a month under load.</para>
///
/// <para><b>Failure semantics.</b> Handler throws -> transaction rolls back -> the inbox row
/// disappears too -> Kafka redelivers -> genuine retry. Handler succeeds -> both commit together
/// -> the offset is committed by the consumer host afterwards. If the process dies in that last
/// gap, redelivery finds the inbox row and skips the side effect. That is "effectively once".</para>
/// </remarks>
public sealed class InboxTransactionRunner<TContext>(
    TContext context,
    ILogger<InboxTransactionRunner<TContext>> logger) : IInboxTransactionRunner
    where TContext : DbContext
{
    public async Task<bool> RunOnceAsync(
        Guid eventId,
        string eventType,
        string consumerName,
        Func<CancellationToken, Task> handle,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handle);

        var alreadyProcessed = await context.Set<InboxMessage>()
            .AnyAsync(m => m.EventId == eventId && m.ConsumerName == consumerName, cancellationToken);

        if (alreadyProcessed)
        {
            return false;
        }

        // The consumer host may already have opened a transaction in a test; respect it.
        var ownsTransaction = context.Database.CurrentTransaction is null;
        var transaction = ownsTransaction
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            context.Set<InboxMessage>().Add(
                new InboxMessage(eventId, consumerName, eventType, DateTime.UtcNow));

            await handle(cancellationToken);
            await context.SaveChangesAsync(cancellationToken);

            if (transaction is not null)
            {
                await transaction.CommitAsync(cancellationToken);
            }

            return true;
        }
        catch (Exception ex) when (TransactionRetryPolicy.IsUniqueViolation(ex))
        {
            // Lost the race with another instance of this consumer group. Not an error: the other
            // instance is committing the exact same side effect right now.
            if (transaction is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            logger.LogInformation(
                "Event {EventId} for {Consumer} was processed concurrently by another instance", eventId, consumerName);
            return false;
        }
        catch
        {
            if (transaction is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            throw;
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }
}
