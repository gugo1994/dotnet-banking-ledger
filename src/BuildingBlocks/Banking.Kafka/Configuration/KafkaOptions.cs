using System.ComponentModel.DataAnnotations;

namespace Banking.Kafka;

/// <summary>
/// Kafka settings bound from configuration section "Kafka".
/// </summary>
/// <remarks>
/// A plain class with public setters because the options binder must write to it; it is validated
/// at startup with data annotations so a missing bootstrap server fails the pod immediately
/// rather than on the first publish.
/// </remarks>
public sealed class KafkaOptions
{
    public const string SectionName = "Kafka";

    [Required]
    public string BootstrapServers { get; set; } = "localhost:29092";

    /// <summary>Prefixed onto every consumer group id, so environments never share offsets.</summary>
    public string ConsumerGroupPrefix { get; set; } = string.Empty;

    /// <summary>Producer publish timeout. The outbox worker retries whatever times out.</summary>
    [Range(1, 120)]
    public int ProduceTimeoutSeconds { get; set; } = 10;

    /// <summary>Attempts a consumer makes before the message goes to the dead-letter topic.</summary>
    [Range(1, 20)]
    public int MaxConsumerRetries { get; set; } = 3;

    /// <summary>Base delay for the consumer's exponential backoff.</summary>
    [Range(10, 60_000)]
    public int RetryBaseDelayMilliseconds { get; set; } = 200;

    /// <summary>Client identifier reported to the broker; shows up in broker logs and metrics.</summary>
    public string ClientId { get; set; } = "banking-service";

    /// <summary>Set false in tests that must run without a broker.</summary>
    public bool Enabled { get; set; } = true;
}
