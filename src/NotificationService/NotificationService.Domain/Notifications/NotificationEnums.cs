namespace NotificationService.Domain.Notifications;

/// <summary>
/// Delivery channels.
/// </summary>
/// <remarks>
/// A flags enum so a preference row can store "email and push" in one column, which keeps the
/// preferences table flat instead of needing a child table per channel. <see cref="None"/> is a
/// legitimate value: a customer may switch every channel off.
/// </remarks>
[Flags]
public enum NotificationChannel
{
    None = 0,
    Email = 1,
    Sms = 2,
    Push = 4,

    All = Email | Sms | Push,
}

/// <summary>
/// What happened, from the customer's point of view.
/// </summary>
/// <remarks>
/// Deliberately NOT the same enum as the integration event type. One event can produce several
/// notifications (a transfer notifies both parties, with different wording), and a customer
/// subscribes to "transfers", not to "bank.transfer.completed.v1". Keeping them separate means a
/// new topic does not force a schema change on every stored preference row.
/// </remarks>
public enum NotificationType
{
    DepositCompleted = 1,
    WithdrawalCompleted = 2,
    WithdrawalFailed = 3,
    TransferSent = 4,
    TransferReceived = 5,
    TransferFailed = 6,
    LowBalance = 7,
    SuspiciousActivity = 8,
}

/// <summary>
/// Lifecycle of a single notification on a single channel.
/// </summary>
/// <remarks>
/// Allowed transitions (enforced by <see cref="Notification"/>):
/// <code>
///   Pending  --send-------> Sending
///   Pending  --suppress---> Skipped        (preferences / quiet hours / no recipient)
///   Sending  --ok---------> Sent           TERMINAL
///   Sending  --transient--> Pending        (retry scheduled with backoff)
///   Sending  --permanent--> Failed         TERMINAL
///   Pending  --budget-gone-> Failed        TERMINAL
/// </code>
/// <para><c>Sent</c> is terminal: a delivered SMS cannot be un-sent, so there is no edge back.
/// A correction is a NEW notification, exactly as a ledger correction is a new entry.</para>
/// </remarks>
public enum NotificationStatus
{
    /// <summary>Created and waiting for its first (or next) delivery attempt.</summary>
    Pending = 0,

    /// <summary>A delivery attempt is in flight.</summary>
    Sending = 1,

    /// <summary>The provider accepted it. TERMINAL.</summary>
    Sent = 2,

    /// <summary>Permanently undeliverable, or the retry budget is spent. TERMINAL.</summary>
    Failed = 3,

    /// <summary>Deliberately not sent: preferences, quiet hours, or no recipient. TERMINAL.</summary>
    Skipped = 4,
}

/// <summary>
/// How a provider failure should be treated.
/// </summary>
/// <remarks>
/// The whole point of this distinction: retrying a <see cref="Transient"/> failure is likely to
/// succeed and costs nothing; retrying a <see cref="Permanent"/> one (a malformed address, an
/// unsubscribed number) will fail identically every time and just burns the retry budget while
/// delaying real traffic behind it.
/// </remarks>
public enum FailureKind
{
    Transient = 1,
    Permanent = 2,
}
