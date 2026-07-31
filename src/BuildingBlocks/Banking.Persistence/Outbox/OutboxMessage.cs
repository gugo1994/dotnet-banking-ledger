using System.Globalization;

namespace Banking.Persistence;

public enum OutboxStatus
{
    Pending = 0,
    /// <summary>Claimed by a worker instance. Prevents two workers publishing the same row.</summary>
    InFlight = 1,
    Published = 2,
    /// <summary>Retry budget exhausted. Needs a human.</summary>
    DeadLettered = 3,
}

/// <summary>
/// An integration event committed alongside the business data that produced it.
/// </summary>
/// <remarks>
/// <para><b>The problem it solves.</b> You cannot atomically write to PostgreSQL and publish to
/// Kafka: they are separate systems and there is no shared transaction. Publish first and the
/// database write may fail, so the world hears about money that never moved. Write first and
/// publish after commit, and a crash in between loses the event forever.</para>
///
/// <para><b>The fix.</b> The event is written as a ROW, in the same transaction as the balance
/// change. Commit is atomic by definition. A separate worker then reads pending rows and publishes
/// them. Delivery becomes at-least-once - never zero - and consumers deduplicate on
/// <see cref="EventId"/>.</para>
///
/// <para>A plain class with private setters: an entity persisted by EF Core whose state machine
/// (Pending -&gt; InFlight -&gt; Published | DeadLettered) is driven by the methods below.</para>
/// </remarks>
public sealed class OutboxMessage
{
    private OutboxMessage()
    {
        // EF Core materialisation.
        EventType = string.Empty;
        AggregateId = string.Empty;
        Topic = string.Empty;
        PayloadJson = string.Empty;
        HeadersJson = string.Empty;
        CorrelationId = string.Empty;
    }

    public OutboxMessage(
        Guid eventId,
        string eventType,
        int eventVersion,
        string topic,
        string aggregateId,
        string payloadJson,
        string headersJson,
        string correlationId,
        string? causationId,
        DateTime occurredAtUtc)
    {
        Id = Guid.CreateVersion7();
        EventId = eventId;
        EventType = eventType;
        EventVersion = eventVersion;
        Topic = topic;
        AggregateId = aggregateId;
        PayloadJson = payloadJson;
        HeadersJson = headersJson;
        CorrelationId = correlationId;
        CausationId = causationId;
        OccurredAtUtc = occurredAtUtc;
        Status = OutboxStatus.Pending;
        NextAttemptAtUtc = occurredAtUtc;
    }

    /// <summary>Row identity. Time-ordered so the pending-rows index stays append-friendly.</summary>
    public Guid Id { get; private set; }

    /// <summary>The envelope's event id - the value consumers deduplicate on.</summary>
    public Guid EventId { get; private set; }

    public string EventType { get; private set; }

    public int EventVersion { get; private set; }

    /// <summary>Versioned destination topic.</summary>
    public string Topic { get; private set; }

    /// <summary>Also the Kafka message key, so ordering per aggregate survives the outbox.</summary>
    public string AggregateId { get; private set; }

    /// <summary>The complete serialised <c>IntegrationEvent&lt;T&gt;</c>.</summary>
    public string PayloadJson { get; private set; }

    public string HeadersJson { get; private set; }

    public string CorrelationId { get; private set; }

    public string? CausationId { get; private set; }

    public DateTime OccurredAtUtc { get; private set; }

    public OutboxStatus Status { get; private set; }

    public DateTime? PublishedAtUtc { get; private set; }

    public int RetryCount { get; private set; }

    /// <summary>Backoff gate: the worker only claims rows whose time has come.</summary>
    public DateTime NextAttemptAtUtc { get; private set; }

    /// <summary>Last failure, truncated. Never contains a full stack trace.</summary>
    public string? LastError { get; private set; }

    /// <summary>Which worker instance holds the claim, for debugging a stuck row.</summary>
    public string? ClaimedBy { get; private set; }

    public DateTime? ClaimedAtUtc { get; private set; }

    /// <summary>Broker coordinates once published - the audit trail for "did it really go out".</summary>
    public int? KafkaPartition { get; private set; }

    public long? KafkaOffset { get; private set; }

    public void MarkClaimed(string workerId, DateTime nowUtc)
    {
        Status = OutboxStatus.InFlight;
        ClaimedBy = workerId;
        ClaimedAtUtc = nowUtc;
    }

    public void MarkPublished(int partition, long offset, DateTime nowUtc)
    {
        Status = OutboxStatus.Published;
        PublishedAtUtc = nowUtc;
        KafkaPartition = partition;
        KafkaOffset = offset;
        LastError = null;
        ClaimedBy = null;
        ClaimedAtUtc = null;
    }

    /// <summary>
    /// Records a failed attempt and schedules the next one with exponential backoff
    /// (1s, 2s, 4s ... capped at 5 minutes), or dead-letters once the budget is gone.
    /// </summary>
    public void MarkFailed(string error, int maxRetries, DateTime nowUtc)
    {
        RetryCount++;
        LastError = error.Length > 1000 ? error[..1000] : error;
        ClaimedBy = null;
        ClaimedAtUtc = null;

        if (RetryCount >= maxRetries)
        {
            Status = OutboxStatus.DeadLettered;
            return;
        }

        Status = OutboxStatus.Pending;
        var delaySeconds = Math.Min(Math.Pow(2, RetryCount - 1), 300);
        NextAttemptAtUtc = nowUtc.AddSeconds(delaySeconds);
    }

    /// <summary>
    /// Recovers a row whose worker died while holding the claim.
    /// </summary>
    /// <remarks>
    /// Without this, a pod that is OOM-killed between claiming and publishing leaves its rows
    /// InFlight forever and those events are never delivered.
    /// </remarks>
    public void ReclaimStale(DateTime nowUtc)
    {
        Status = OutboxStatus.Pending;
        ClaimedBy = null;
        ClaimedAtUtc = null;
        NextAttemptAtUtc = nowUtc;
    }

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture,
            $"{EventType} v{EventVersion} -> {Topic} [{Status}] retries={RetryCount}");
}
