using Banking.EventContracts;

namespace Banking.Kafka;

/// <summary>
/// Publishes an already-serialised envelope to Kafka.
/// </summary>
/// <remarks>
/// <para><b>Deliberately low-level and deliberately not injected into handlers.</b> Business code
/// never calls this - it writes an outbox row inside its database transaction, and the outbox
/// worker is the only caller here. That is what makes the "no distributed transaction between
/// PostgreSQL and Kafka" rule enforceable rather than aspirational (ADR-0007).</para>
/// <para>The interface exists so the outbox worker can be integration-tested against an in-memory
/// publisher, and so the Kafka client type never leaks into the persistence layer.</para>
/// </remarks>
public interface IEventPublisher
{
    /// <summary>
    /// Publishes and waits for the broker acknowledgement.
    /// </summary>
    /// <param name="topic">Versioned topic name from <see cref="Topics"/>.</param>
    /// <param name="key">Partition key - always the aggregate id, for per-entity ordering.</param>
    /// <param name="payloadJson">The serialised <see cref="IntegrationEvent{TPayload}"/>.</param>
    /// <param name="headers">Envelope metadata mirrored into Kafka headers.</param>
    /// <returns>Partition and offset the broker assigned - persisted for traceability.</returns>
    Task<PublishResult> PublishAsync(
        string topic,
        string key,
        string payloadJson,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken);
}

/// <summary>Where the broker actually put the message.</summary>
public readonly record struct PublishResult(string Topic, int Partition, long Offset);
