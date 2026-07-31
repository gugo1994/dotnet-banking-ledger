namespace Banking.Persistence;

/// <summary>
/// Record that a consumer has already processed a given event.
/// </summary>
/// <remarks>
/// <para>Kafka gives at-least-once delivery, so every consumer that has a persistent side effect
/// WILL eventually see the same event twice - after a rebalance, after a crash between the
/// database commit and the offset commit, or after an outbox retry. Without this table, a
/// redelivered "money deposited" produces a second SMS and a second audit record.</para>
///
/// <para>The primary key is <c>(ConsumerName, EventId)</c>: the same event legitimately has to be
/// processed by the notification service AND the audit service, so deduplication is per consumer
/// group, not global.</para>
///
/// <para>The row is inserted IN THE SAME TRANSACTION as the side effect. If the handler throws,
/// the insert rolls back too and the retry is genuinely a retry. If the insert violates the unique
/// index, this delivery is a duplicate and the whole thing rolls back without doing the work
/// twice - the unique index, not application logic, is what makes it correct under concurrency.</para>
/// </remarks>
public sealed class InboxMessage
{
    private InboxMessage()
    {
        ConsumerName = string.Empty;
        EventType = string.Empty;
    }

    public InboxMessage(Guid eventId, string consumerName, string eventType, DateTime processedAtUtc)
    {
        EventId = eventId;
        ConsumerName = consumerName;
        EventType = eventType;
        ProcessedAtUtc = processedAtUtc;
        Result = InboxProcessingResult.Processed;
    }

    public Guid EventId { get; private set; }

    /// <summary>Consumer group name. Part of the composite primary key.</summary>
    public string ConsumerName { get; private set; }

    public string EventType { get; private set; }

    public DateTime ProcessedAtUtc { get; private set; }

    public InboxProcessingResult Result { get; private set; }

    /// <summary>Set when the handler deliberately declined the event (e.g. filtered by preference).</summary>
    public string? Notes { get; private set; }

    public void MarkSkipped(string reason)
    {
        Result = InboxProcessingResult.Skipped;
        Notes = reason.Length > 500 ? reason[..500] : reason;
    }
}

public enum InboxProcessingResult
{
    Processed = 0,
    /// <summary>Handled, but deliberately produced no side effect.</summary>
    Skipped = 1,
}
