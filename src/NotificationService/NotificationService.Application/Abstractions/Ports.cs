using Banking.SharedKernel;
using NotificationService.Domain.Notifications;
using NotificationService.Domain.Preferences;

namespace NotificationService.Application.Abstractions;

/// <summary>Notification persistence.</summary>
/// <remarks>
/// Non-generic and explicit about locking, for the same reason as
/// <c>IAccountRepository</c> in the ledger service (ADR-0013): <see cref="ClaimDueForDeliveryAsync"/>
/// is the method that makes multi-instance delivery safe, and a generic <c>IRepository&lt;T&gt;</c>
/// would have nowhere to put it.
/// </remarks>
public interface INotificationRepository
{
    void Add(Notification notification);

    Task<Notification?> FindAsync(NotificationId id, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically claims up to <paramref name="batchSize"/> notifications that are due for a
    /// delivery attempt, using <c>FOR UPDATE SKIP LOCKED</c>.
    /// </summary>
    /// <remarks>
    /// Every instance of this service runs the delivery worker. <c>SKIP LOCKED</c> is what lets
    /// them all make progress without ever selecting the same row - no leader election, no
    /// distributed lock. Exactly the mechanism the outbox publisher uses.
    /// </remarks>
    Task<IReadOnlyList<Notification>> ClaimDueForDeliveryAsync(
        int batchSize, DateTime nowUtc, CancellationToken cancellationToken);

    /// <summary>Keyset-paginated history for one customer, newest first.</summary>
    Task<Page<Notification>> ListForCustomerAsync(
        CustomerId customerId, PageRequest page, CancellationToken cancellationToken);

    /// <summary>
    /// Counts recent failures of a given type, for repeated-failure ("suspicious") detection.
    /// </summary>
    Task<int> CountRecentAsync(
        CustomerId customerId, NotificationType type, DateTime sinceUtc, CancellationToken cancellationToken);
}

public interface IPreferencesRepository
{
    Task<NotificationPreferences?> FindAsync(CustomerId customerId, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the customer's preferences, creating the conservative default row if none exists.
    /// </summary>
    /// <remarks>
    /// Events can legitimately arrive before a customer has ever opened the preferences screen, and
    /// before the <c>CustomerCreated</c> consumer has run. Creating the default on demand means a
    /// notification is never lost to a race between two topics.
    /// </remarks>
    Task<NotificationPreferences> GetOrCreateAsync(CustomerId customerId, CancellationToken cancellationToken);

    void Add(NotificationPreferences preferences);
}

/// <summary>Transaction boundary control. Explicit, for the same reasons as in the ledger service.</summary>
public interface IUnitOfWork
{
    Task<IAsyncDisposable> BeginTransactionAsync(CancellationToken cancellationToken);

    Task SaveChangesAsync(CancellationToken cancellationToken);

    Task CommitAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Enqueues <c>bank.notification.sent.v1</c> / <c>bank.notification.failed.v1</c> outbox rows.
/// </summary>
/// <remarks>
/// Called INSIDE the delivery transaction, before <c>SaveChanges</c>, so the published fact and
/// the stored status can never disagree. The implementation lives in Infrastructure because it
/// needs the DbContext; the Application layer only knows this shape.
/// </remarks>
public interface INotificationOutbox
{
    void EnqueueSent(Notification notification, string correlationId, DateTime occurredAtUtc);

    void EnqueueFailed(Notification notification, bool willRetry, string correlationId, DateTime occurredAtUtc);
}

/// <summary>Re-runs a unit of work after a transient PostgreSQL failure. See ledger ADR notes.</summary>
public interface ITransactionRetryPolicy
{
    Task<T> ExecuteAsync<T>(
        string operationName, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken);
}
