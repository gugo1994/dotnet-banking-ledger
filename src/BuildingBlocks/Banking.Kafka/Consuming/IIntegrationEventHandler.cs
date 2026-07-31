namespace Banking.Kafka;

/// <summary>
/// Wraps the business side effect so the consumer host can run it and the inbox insert in one
/// local transaction. Implemented once per service in its Infrastructure layer.
/// </summary>
public interface IInboxTransactionRunner
{
    /// <summary>
    /// Runs <paramref name="handle"/> and records <paramref name="eventId"/> as processed, atomically.
    /// </summary>
    /// <returns>
    /// <c>false</c> when the event id was already present, meaning the side effect was skipped.
    /// </returns>
    Task<bool> RunOnceAsync(
        Guid eventId,
        string eventType,
        string consumerName,
        Func<CancellationToken, Task> handle,
        CancellationToken cancellationToken);
}
