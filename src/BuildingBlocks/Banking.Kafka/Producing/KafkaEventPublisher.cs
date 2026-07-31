using System.Diagnostics;
using System.Text;
using Banking.EventContracts;
using Banking.Observability;
using Banking.SharedKernel;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Banking.Kafka;

/// <summary>
/// <see cref="IEventPublisher"/> over <c>Confluent.Kafka</c>.
/// </summary>
/// <remarks>
/// <para><b>Producer configuration, and why each setting matters:</b></para>
/// <list type="bullet">
/// <item><c>Acks = All</c> - the leader waits for all in-sync replicas. Anything less can lose an
/// acknowledged message when a broker dies, which for a payment event means a notification or an
/// audit record that silently never happens.</item>
/// <item><c>EnableIdempotence = true</c> - the producer tags each message with a sequence number so
/// a broker-side retry cannot duplicate it. This is per-producer-session de-duplication, NOT
/// end-to-end exactly-once: if this process crashes after the broker persisted the message but
/// before the outbox row was marked published, the outbox will publish it again with a new
/// sequence. That is why consumers still need the inbox. See docs/08-outbox-inbox.md.</item>
/// <item><c>MaxInFlight = 5</c> - the highest value that still preserves ordering when idempotence
/// is on.</item>
/// <item><c>CompressionType = Zstd</c> - JSON envelopes compress ~5x; cheap CPU for real bandwidth.</item>
/// </list>
///
/// <para>C#: implements <see cref="IDisposable"/> because <see cref="IProducer{TKey,TValue}"/> owns
/// an unmanaged librdkafka handle and background threads. Registered as a SINGLETON - a producer is
/// thread-safe and expensive to build, so creating one per request is a classic Kafka mistake.</para>
/// </remarks>
public sealed class KafkaEventPublisher : IEventPublisher, IDisposable
{
    private readonly IProducer<string, string> _producer;
    private readonly ILogger<KafkaEventPublisher> _logger;
    private readonly TimeSpan _produceTimeout;

    public KafkaEventPublisher(IOptions<KafkaOptions> options, ILogger<KafkaEventPublisher> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _logger = logger;

        var config = new ProducerConfig
        {
            BootstrapServers = options.Value.BootstrapServers,
            ClientId = options.Value.ClientId,
            Acks = Acks.All,
            EnableIdempotence = true,
            MaxInFlight = 5,
            MessageSendMaxRetries = 10,
            RetryBackoffMs = 100,
            CompressionType = CompressionType.Zstd,
            LingerMs = 5,
            EnableDeliveryReports = true,
        };

        _produceTimeout = TimeSpan.FromSeconds(options.Value.ProduceTimeoutSeconds);
        _producer = new ProducerBuilder<string, string>(config)
            .SetErrorHandler((_, error) =>
                _logger.LogError("Kafka producer error {Code}: {Reason} (fatal: {Fatal})",
                    error.Code, error.Reason, error.IsFatal))
            .Build();
    }

    public async Task<PublishResult> PublishAsync(
        string topic,
        string key,
        string payloadJson,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(topic);
        ArgumentNullException.ThrowIfNull(headers);

        using var activity = BankingTelemetry.StartActivity($"kafka.publish {topic}", ActivityKind.Producer);
        activity?.SetTag("messaging.system", "kafka");
        activity?.SetTag("messaging.destination.name", topic);
        activity?.SetTag("messaging.kafka.message.key", key);

        var message = new Message<string, string>
        {
            Key = key,
            Value = payloadJson,
            Headers = BuildHeaders(headers),
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_produceTimeout);

        try
        {
            // ProduceAsync completes only after the broker acknowledges (Acks.All), so a
            // successful return really does mean "durably stored on every in-sync replica".
            var result = await _producer.ProduceAsync(topic, message, timeout.Token);

            BankingTelemetry.OutboxPublished.Add(1, new KeyValuePair<string, object?>("topic", topic));
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Published to {Topic}[{Partition}]@{Offset} key {Key}",
                    topic, result.Partition.Value, result.Offset.Value, key);
            }

            return new PublishResult(topic, result.Partition.Value, result.Offset.Value);
        }
        catch (ProduceException<string, string> ex)
        {
            BankingTelemetry.OutboxPublishFailures.Add(1,
                new KeyValuePair<string, object?>("topic", topic),
                new KeyValuePair<string, object?>("error_code", ex.Error.Code.ToString()));

            activity?.SetStatus(ActivityStatusCode.Error, ex.Error.Reason);
            _logger.LogError(ex, "Failed to publish to {Topic}: {Reason}", topic, ex.Error.Reason);
            throw;
        }
    }

    private static Headers BuildHeaders(IReadOnlyDictionary<string, string> headers)
    {
        var kafkaHeaders = new Headers();
        foreach (var (name, value) in headers)
        {
            kafkaHeaders.Add(name, Encoding.UTF8.GetBytes(value ?? string.Empty));
        }

        kafkaHeaders.Add(EventHeaders.ContentType, "application/json"u8.ToArray());
        return kafkaHeaders;
    }

    public void Dispose()
    {
        // Block until queued messages are acknowledged; losing them on shutdown would mean an
        // outbox row marked published whose message never reached the broker.
        _producer.Flush(TimeSpan.FromSeconds(10));
        _producer.Dispose();
    }
}
