using System.Text.Json.Serialization;

namespace Banking.EventContracts;

/// <summary>
/// The envelope every message on every topic is wrapped in.
/// </summary>
/// <remarks>
/// <para>WHY A RECORD: it is an immutable data contract with value equality - the textbook case
/// for <c>record</c>. It is also <c>sealed</c>, because a subclass would serialise extra fields
/// that consumers cannot possibly know about.</para>
///
/// <para>WHY AN ENVELOPE AT ALL. Putting the payload naked on the topic means every consumer
/// re-invents "which version is this", "what correlates this to a user request", "have I seen this
/// id before". The envelope makes all of that uniform and lets the generic
/// <c>KafkaConsumerService</c> handle deduplication and tracing without knowing any payload type.</para>
///
/// <list type="table">
/// <item><term>EventId</term><description>Deduplication key. The inbox is keyed on it.</description></item>
/// <item><term>EventType</term><description>Routing/telemetry discriminator, e.g. "bank.money.deposited".</description></item>
/// <item><term>EventVersion</term><description>Payload schema version. See docs/07-kafka-events.md for the compatibility rules.</description></item>
/// <item><term>CorrelationId</term><description>Same value for everything caused by one inbound HTTP request.</description></item>
/// <item><term>CausationId</term><description>The id of the message that directly caused this one. CorrelationId gives you the tree, CausationId gives you the edges.</description></item>
/// <item><term>AggregateId</term><description>Also used as the Kafka message KEY, which is what guarantees per-account ordering.</description></item>
/// </list>
/// </remarks>
public sealed record IntegrationEvent<TPayload>(
    Guid EventId,
    string EventType,
    int EventVersion,
    DateTime OccurredAtUtc,
    string CorrelationId,
    string? CausationId,
    string AggregateId,
    TPayload Payload)
    where TPayload : notnull
;

/// <summary>Non-generic factory for <see cref="IntegrationEvent{TPayload}"/>.</summary>
/// <remarks>
/// Separate class so type inference works (<c>IntegrationEvent.Create(..., payload, ...)</c>
/// infers TPayload) and so CA1000 - no static members on generic types - is respected.
/// </remarks>
public static class IntegrationEvent
{
    /// <summary>Stamps a fresh v7 (time-ordered) EventId and the supplied timestamp.</summary>
    public static IntegrationEvent<TPayload> Create<TPayload>(
        string eventType,
        int eventVersion,
        string aggregateId,
        TPayload payload,
        string correlationId,
        DateTime occurredAtUtc,
        string? causationId = null)
        where TPayload : notnull =>
        new(Guid.CreateVersion7(), eventType, eventVersion, occurredAtUtc,
            correlationId, causationId, aggregateId, payload);
}

/// <summary>
/// The envelope with the payload still as raw JSON.
/// </summary>
/// <remarks>
/// Used by infrastructure that must read the metadata without knowing the payload type: the outbox
/// publisher, the dead-letter writer, and the consumer's deduplication step. Deserialising into
/// <c>IntegrationEvent&lt;JsonElement&gt;</c> means an unknown or newer payload never crashes the
/// pipeline - it can still be logged, keyed and dead-lettered.
/// </remarks>
public sealed record IntegrationEventEnvelope(
    Guid EventId,
    string EventType,
    int EventVersion,
    DateTime OccurredAtUtc,
    string CorrelationId,
    string? CausationId,
    string AggregateId,
    [property: JsonPropertyName("payload")] System.Text.Json.JsonElement Payload);

/// <summary>Kafka header names. Constants, so a typo is a compile error rather than a silent miss.</summary>
public static class EventHeaders
{
    public const string EventId = "x-event-id";
    public const string EventType = "x-event-type";
    public const string EventVersion = "x-event-version";
    public const string CorrelationId = "x-correlation-id";
    public const string CausationId = "x-causation-id";
    public const string OccurredAt = "x-occurred-at";
    public const string ContentType = "content-type";

    /// <summary>Set by the DLQ writer so a human can see why a message was parked.</summary>
    public const string DeadLetterReason = "x-dead-letter-reason";
    public const string DeadLetterSourceTopic = "x-dead-letter-source-topic";
    public const string DeadLetterAttempts = "x-dead-letter-attempts";
}
