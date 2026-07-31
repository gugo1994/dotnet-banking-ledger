using System.Text.Json;
using Banking.Kafka;
using Banking.Observability;
using Banking.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Persistence;

public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";

    /// <summary>Rows claimed per cycle. Larger batches amortise the round trip; too large holds locks.</summary>
    public int BatchSize { get; set; } = 50;

    public int PollIntervalMilliseconds { get; set; } = 500;

    /// <summary>Attempts before a row is dead-lettered and alerted on.</summary>
    public int MaxRetries { get; set; } = 10;

    /// <summary>How long a claim may be held before another worker may steal it.</summary>
    public int StaleClaimMinutes { get; set; } = 5;

    /// <summary>Published rows older than this are deleted by the cleanup pass.</summary>
    public int RetentionDays { get; set; } = 7;

    public bool Enabled { get; set; } = true;
}

/// <summary>
/// Publishes outbox rows to Kafka. Safe to run on every instance of the service.
/// </summary>
/// <remarks>
/// <para><b>How two workers avoid publishing the same row.</b> Claiming uses
/// <c>SELECT ... FOR UPDATE SKIP LOCKED</c>. Worker A locks the rows it selected; worker B's
/// identical query SKIPS those locked rows instead of blocking on them and returns the next ones.
/// Both make progress, neither sees the same row, and there is no leader election, no distributed
/// lock and no advisory lock to leak. This is the single most useful PostgreSQL pattern for
/// queue-like workloads.</para>
///
/// <para><b>Claim and publish are separate transactions on purpose.</b> Holding a row lock while
/// waiting on a network round trip to Kafka would serialise the whole system on broker latency.
/// So: short transaction to claim -> publish -> short transaction to mark published.</para>
///
/// <para><b>Crash between publish and mark-published = duplicate delivery.</b> That is accepted and
/// unavoidable without a distributed transaction. The consumer's inbox is what makes it harmless.
/// Anyone claiming exactly-once here is selling something.</para>
///
/// <para>C#: <see cref="BackgroundService"/> plus <see cref="IServiceScopeFactory"/> - a hosted
/// service is a singleton, so it cannot take a scoped DbContext in its constructor and must create
/// a scope per cycle. Getting this wrong is the most common EF Core-in-a-worker bug.</para>
/// </remarks>
public sealed class OutboxPublisherWorker<TContext>(
    IServiceScopeFactory scopeFactory,
    IEventPublisher publisher,
    IOptions<OutboxOptions> options,
    ILogger<OutboxPublisherWorker<TContext>> logger) : BackgroundService
    where TContext : DbContext
{
    private readonly OutboxOptions _options = options.Value;
    private readonly string _workerId = $"{Environment.MachineName}:{Environment.ProcessId}";
    private DateTime _lastCleanupUtc = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogWarning("Outbox publisher disabled by configuration");
            return;
        }

        logger.LogInformation("Outbox publisher {WorkerId} started (batch {Batch})",
            _workerId, _options.BatchSize);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var published = await PublishBatchAsync(stoppingToken);
                await MaybeCleanupAsync(stoppingToken);

                // Idle backoff only: when there was a full batch, come straight back for more.
                if (published < _options.BatchSize)
                {
                    await Task.Delay(_options.PollIntervalMilliseconds, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // The worker must survive any single-cycle failure.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                logger.LogError(ex, "Outbox publish cycle failed; backing off");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        logger.LogInformation("Outbox publisher {WorkerId} stopped", _workerId);
    }

    private async Task<int> PublishBatchAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        var nowUtc = DateTime.UtcNow;

        var claimed = await ClaimAsync(context, nowUtc, cancellationToken);
        if (claimed.Count == 0)
        {
            return 0;
        }

        foreach (var message in claimed)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var headers = JsonSerializer.Deserialize<Dictionary<string, string>>(
                    message.HeadersJson, EventSerializer.Options) ?? [];

                var result = await publisher.PublishAsync(
                    message.Topic, message.AggregateId, message.PayloadJson, headers, cancellationToken);

                message.MarkPublished(result.Partition, result.Offset, DateTime.UtcNow);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Leave the row InFlight; the stale-claim sweep will hand it back.
                throw;
            }
#pragma warning disable CA1031 // Any publish failure must become a retry, not a crash.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                message.MarkFailed(ex.Message, _options.MaxRetries, DateTime.UtcNow);
                if (message.Status == OutboxStatus.DeadLettered)
                {
                    BankingTelemetry.OutboxDeadLettered.Add(1,
                        new KeyValuePair<string, object?>("topic", message.Topic));
                    logger.LogCritical(ex,
                        "Outbox message {EventId} ({EventType}) dead-lettered after {Retries} retries",
                        message.EventId, message.EventType, message.RetryCount);
                }
            }
        }

        await context.SaveChangesAsync(cancellationToken);
        return claimed.Count;
    }

    /// <summary>
    /// Atomically claims up to BatchSize due rows using FOR UPDATE SKIP LOCKED.
    /// </summary>
    private async Task<List<OutboxMessage>> ClaimAsync(
        TContext context, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var staleBefore = nowUtc.AddMinutes(-_options.StaleClaimMinutes);

        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        // Raw SQL because EF Core cannot express FOR UPDATE SKIP LOCKED, and this is exactly the
        // kind of place where hiding SQL behind a generic repository would cost correctness.
        // Rows are ordered by occurred_at so per-aggregate ordering survives the outbox.
        // NOTE ON THE STRING FORM: `$$"""..."""` means interpolation holes need DOUBLE braces,
        // so the single-brace {0}/{1}/{2} below stay literal and become real SQL PARAMETERS.
        // The only interpolated values are compile-time constants (table name, enum values) -
        // no user input is ever concatenated into SQL here.
        var sql = $$"""
            SELECT id
            FROM {{MessagingTables.Outbox}}
            WHERE (status = {{(int)OutboxStatus.Pending}} AND next_attempt_at_utc <= {0})
               OR (status = {{(int)OutboxStatus.InFlight}} AND claimed_at_utc < {1})
            ORDER BY occurred_at_utc
            LIMIT {2}
            FOR UPDATE SKIP LOCKED
            """;

        var ids = await context.Database
            .SqlQueryRaw<Guid>(sql, nowUtc, staleBefore, _options.BatchSize)
            .ToListAsync(cancellationToken);

        if (ids.Count == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return [];
        }

        var messages = await context.Set<OutboxMessage>()
            .Where(m => ids.Contains(m.Id))
            .OrderBy(m => m.OccurredAtUtc)
            .ToListAsync(cancellationToken);

        foreach (var message in messages)
        {
            message.MarkClaimed(_workerId, nowUtc);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return messages;
    }

    /// <summary>Deletes published rows past the retention horizon, at most once an hour.</summary>
    private async Task MaybeCleanupAsync(CancellationToken cancellationToken)
    {
        var nowUtc = DateTime.UtcNow;
        if (nowUtc - _lastCleanupUtc < TimeSpan.FromHours(1))
        {
            return;
        }

        _lastCleanupUtc = nowUtc;
        using var scope = scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        var cutoff = nowUtc.AddDays(-_options.RetentionDays);

        // ExecuteDeleteAsync issues one DELETE statement instead of loading entities to delete
        // them one by one - the difference between a second and an afternoon on a large table.
        var deleted = await context.Set<OutboxMessage>()
            .Where(m => m.Status == OutboxStatus.Published && m.PublishedAtUtc < cutoff)
            .ExecuteDeleteAsync(cancellationToken);

        if (deleted > 0)
        {
            logger.LogInformation("Outbox cleanup removed {Count} published rows older than {Cutoff:O}",
                deleted, cutoff);
        }
    }
}
