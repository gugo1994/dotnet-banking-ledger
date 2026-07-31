using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Banking.EventContracts;
using Banking.Observability;
using Banking.SharedKernel;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Kafka;

/// <summary>Which topic a consumer subscribes to, and where its poison messages go.</summary>
public sealed record ConsumerSubscription(string Topic, string ConsumerGroup, string DeadLetterTopic);

/// <summary>
/// Long-running Kafka consumer for one payload type: poll, deduplicate, handle, commit.
/// </summary>
/// <remarks>
/// <para><b>The delivery guarantee is at-least-once, and the code says so honestly.</b> The offset
/// is committed only AFTER the handler and the inbox row have committed to PostgreSQL. If the
/// process dies in the window between those two commits, Kafka redelivers - and the inbox
/// recognises the EventId and skips the side effect. That combination is what people mean by
/// "effectively once". Kafka transactions could make the Kafka side exactly-once, but the side
/// effect is a PostgreSQL write in another system, so a true end-to-end exactly-once does not
/// exist here and this code never claims it.</para>
///
/// <para><b>Manual commits.</b> <c>EnableAutoCommit = false</c>. Auto-commit acknowledges on a
/// timer, so a crash can advance the offset past a message that was never handled - silent data
/// loss, the failure mode you least want in a bank.</para>
///
/// <para><b>Retry then dead-letter.</b> Transient failures are retried in-process with exponential
/// backoff. A message that still fails is written to the group's dead-letter topic with the reason
/// in its headers, and only then is the offset committed. Blocking the partition forever on one
/// poison message would stop every other customer's events behind it.</para>
///
/// <para>C#: <see cref="BackgroundService"/> gives a hosted <c>ExecuteAsync</c> with a
/// <see cref="CancellationToken"/> the host cancels on shutdown. The blocking
/// <c>Consume</c> call runs on a dedicated thread via <c>Task.Run</c>, so it never occupies a
/// thread-pool thread for its whole life.</para>
/// </remarks>
public abstract class KafkaConsumerService<TPayload>(
    ConsumerSubscription subscription,
    IOptions<KafkaOptions> kafkaOptions,
    IServiceScopeFactory scopeFactory,
    IEventPublisher deadLetterPublisher,
    ILogger logger) : BackgroundService
    where TPayload : notnull
{
    private readonly KafkaOptions _options = kafkaOptions.Value;

    /// <summary>Set once the consumer has joined its group; drives the readiness health check.</summary>
    public bool IsRunning { get; private set; }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            logger.LogWarning("Kafka disabled by configuration; {Topic} consumer will not start",
                subscription.Topic);
            return Task.CompletedTask;
        }

        // Consume() blocks. Long-running work belongs on its own thread, not the thread pool.
        return Task.Factory.StartNew(
            () => ConsumeLoopAsync(stoppingToken),
            stoppingToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    private async Task ConsumeLoopAsync(CancellationToken stoppingToken)
    {
        var groupId = string.Concat(_options.ConsumerGroupPrefix, subscription.ConsumerGroup);
        var config = new ConsumerConfig
        {
            BootstrapServers = _options.BootstrapServers,
            GroupId = groupId,
            ClientId = $"{_options.ClientId}-{subscription.Topic}",

            // Never auto-commit: the offset must follow the database commit, not a timer.
            EnableAutoCommit = false,
            EnableAutoOffsetStore = false,

            // A brand new group starts at the beginning so a freshly deployed consumer
            // does not silently skip history.
            AutoOffsetReset = AutoOffsetReset.Earliest,

            // Cooperative rebalancing: adding an instance moves only some partitions instead of
            // stopping every consumer in the group ("stop the world") on each deploy.
            PartitionAssignmentStrategy = PartitionAssignmentStrategy.CooperativeSticky,
            SessionTimeoutMs = 45_000,
            MaxPollIntervalMs = 300_000,
        };

        using var consumer = new ConsumerBuilder<string, string>(config)
            .SetErrorHandler((_, e) => logger.LogError("Kafka consumer error {Code}: {Reason}", e.Code, e.Reason))
            .SetPartitionsAssignedHandler((_, parts) => LogRebalance(logger, groupId, "assigned", parts))
            .SetPartitionsRevokedHandler((_, parts) => LogRebalance(logger, groupId, "revoked", parts))
            .Build();

        consumer.Subscribe(subscription.Topic);
        IsRunning = true;
        logger.LogInformation("Consuming {Topic} as group {Group}", subscription.Topic, groupId);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<string, string>? result;
                try
                {
                    // Short timeout so shutdown is responsive; null simply means "nothing yet".
                    result = consumer.Consume(TimeSpan.FromMilliseconds(500));
                }
                catch (ConsumeException ex)
                {
                    logger.LogError(ex, "Consume failed on {Topic}", subscription.Topic);
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                    continue;
                }

                if (result?.Message is null)
                {
                    continue;
                }

                await ProcessWithRetriesAsync(result, stoppingToken);

                // Only now is it safe to acknowledge: the side effect is durably committed
                // (or the message is durably parked in the DLQ).
                consumer.StoreOffset(result);
                consumer.Commit(result);
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("{Topic} consumer stopping", subscription.Topic);
        }
        finally
        {
            IsRunning = false;
            // Leaves the group cleanly so the broker rebalances immediately instead of waiting
            // for the session timeout to expire.
            consumer.Close();
        }
    }

    private async Task ProcessWithRetriesAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
    {
        var topic = subscription.Topic;
        var attempt = 0;
        Exception? lastError = null;

        while (attempt < _options.MaxConsumerRetries)
        {
            attempt++;
            try
            {
                await ProcessOnceAsync(result, cancellationToken);

                BankingTelemetry.EventsConsumed.Add(1,
                    new KeyValuePair<string, object?>("topic", topic),
                    new KeyValuePair<string, object?>("group", subscription.ConsumerGroup),
                    new KeyValuePair<string, object?>("result", "ok"));
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (JsonException ex)
            {
                // A malformed payload will never parse, no matter how many times we try.
                // Retrying it just delays every message behind it.
                lastError = ex;
                logger.LogError(ex, "Unparseable message on {Topic}@{Offset}; dead-lettering immediately",
                    topic, result.Offset.Value);
                break;
            }
#pragma warning disable CA1031 // The whole point of a DLQ is to survive an unknown handler failure.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                lastError = ex;
                logger.LogWarning(ex, "Handling {Topic}@{Offset} failed (attempt {Attempt}/{Max})",
                    topic, result.Offset.Value, attempt, _options.MaxConsumerRetries);

                if (attempt < _options.MaxConsumerRetries)
                {
                    // Exponential backoff with jitter: without jitter, every instance of a
                    // consumer group retries in lockstep and hammers the database together.
                    var delay = TimeSpan.FromMilliseconds(
                        _options.RetryBaseDelayMilliseconds * Math.Pow(2, attempt - 1)
                        + Random.Shared.Next(0, 100));
                    await Task.Delay(delay, cancellationToken);
                }
            }
        }

        await DeadLetterAsync(result, lastError, attempt, cancellationToken);
    }

    private async Task ProcessOnceAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
    {
        // Parsed twice on purpose: once loosely to read metadata even when the payload shape is
        // unknown, once strongly to hand a typed event to the handler.
        var envelope = EventSerializer.Deserialize<IntegrationEventEnvelope>(result.Message.Value)
            ?? throw new JsonException("Envelope deserialised to null.");

        using var activity = BankingTelemetry.StartActivity(
            $"kafka.consume {subscription.Topic}", ActivityKind.Consumer);
        activity?.SetTag("messaging.system", "kafka");
        activity?.SetTag("messaging.source.name", subscription.Topic);
        activity?.SetTag("messaging.kafka.consumer.group", subscription.ConsumerGroup);
        activity?.SetTag("banking.event_id", envelope.EventId);
        activity?.SetTag("banking.correlation_id", envelope.CorrelationId);

        using var scope = scopeFactory.CreateScope();
        var inbox = scope.ServiceProvider.GetRequiredService<IInboxTransactionRunner>();
        var handler = scope.ServiceProvider.GetRequiredService<IIntegrationEventHandler<TPayload>>();

        var typed = EventSerializer.Deserialize<IntegrationEvent<TPayload>>(result.Message.Value)
            ?? throw new JsonException($"Payload for {envelope.EventType} deserialised to null.");

        using (logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = envelope.CorrelationId,
            ["EventId"] = envelope.EventId,
            ["EventType"] = envelope.EventType,
        }))
        {
            // The inbox runner opens the transaction, checks for the EventId, runs the handler and
            // inserts the inbox row - all or nothing.
            var executed = await inbox.RunOnceAsync(
                envelope.EventId,
                envelope.EventType,
                subscription.ConsumerGroup,
                ct => handler.HandleAsync(typed, ct),
                cancellationToken);

            if (!executed)
            {
                BankingTelemetry.InboxDuplicates.Add(1,
                    new KeyValuePair<string, object?>("topic", subscription.Topic),
                    new KeyValuePair<string, object?>("group", subscription.ConsumerGroup));
                logger.LogInformation("Duplicate event {EventId} on {Topic} skipped by inbox",
                    envelope.EventId, subscription.Topic);
            }
        }
    }

    private async Task DeadLetterAsync(
        ConsumeResult<string, string> result,
        Exception? error,
        int attempts,
        CancellationToken cancellationToken)
    {
        var reason = error?.Message ?? "unknown";
        logger.LogError(error, "Dead-lettering {Topic}@{Offset} after {Attempts} attempts to {Dlq}",
            subscription.Topic, result.Offset.Value, attempts, subscription.DeadLetterTopic);

        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [EventHeaders.DeadLetterReason] = Truncate(reason, 512),
            [EventHeaders.DeadLetterSourceTopic] = subscription.Topic,
            [EventHeaders.DeadLetterAttempts] = attempts.ToString(CultureInfo.InvariantCulture),
        };

        foreach (var header in result.Message.Headers ?? [])
        {
            headers.TryAdd(header.Key, Encoding.UTF8.GetString(header.GetValueBytes()));
        }

        try
        {
            await deadLetterPublisher.PublishAsync(
                subscription.DeadLetterTopic,
                result.Message.Key ?? string.Empty,
                result.Message.Value,
                headers,
                cancellationToken);

            BankingTelemetry.ConsumerDeadLettered.Add(1,
                new KeyValuePair<string, object?>("topic", subscription.Topic),
                new KeyValuePair<string, object?>("group", subscription.ConsumerGroup));
        }
#pragma warning disable CA1031 // If even the DLQ write fails, keep the consumer alive.
        catch (Exception dlqError)
#pragma warning restore CA1031
        {
            // Committing anyway would silently drop the message. Not committing would block the
            // partition forever. We log loudly and commit: the message is recoverable from the
            // source topic within its retention window, and a stuck partition is worse.
            logger.LogCritical(dlqError,
                "DEAD LETTER WRITE FAILED for {Topic}@{Offset}. Message will be skipped. Manual replay required.",
                subscription.Topic, result.Offset.Value);
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];

    /// <summary>
    /// Rebalance logging, guarded by <c>IsEnabled</c> because joining the partition list allocates
    /// and rebalances can be frequent during a rolling deploy.
    /// </summary>
    private static void LogRebalance<T>(ILogger logger, string groupId, string action, IEnumerable<T> partitions)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("{Group} {Action} {Partitions}", groupId, action, string.Join(",", partitions));
        }
    }
}
