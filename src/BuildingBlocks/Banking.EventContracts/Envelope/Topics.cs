namespace Banking.EventContracts;

/// <summary>
/// Every topic and event type in the system, in one place.
/// </summary>
/// <remarks>
/// <para><b>Naming:</b> <c>bank.&lt;aggregate&gt;.&lt;past-tense-fact&gt;.v&lt;n&gt;</c>.
/// The version is in the TOPIC NAME, not only in the envelope, so an incompatible schema change is
/// a new topic that old consumers simply never see - rather than a poison message that crashes
/// them at 3am. Compatible changes (adding an optional field) bump only
/// <c>EventVersion</c> inside the envelope and stay on the same topic.</para>
///
/// <para><b>Why not one topic per event type per service?</b> Topics are not free: each one costs
/// partitions, file handles, metadata and consumer threads. These are grouped by aggregate and by
/// the fact they represent, which is the granularity consumers actually subscribe at.</para>
///
/// <para><b>Partition key</b> is always the aggregate id (account id, customer id). Kafka only
/// guarantees ordering WITHIN a partition, so keying by account is what makes
/// "deposit then withdrawal on account X" arrive in that order. Keying by, say, transaction id
/// would spread one account's events across partitions and destroy that guarantee.</para>
/// </remarks>
public static class Topics
{
    // ---- Identity -----------------------------------------------------------------------
    public const string UserRegistered = "bank.identity.user-registered.v1";

    // ---- Customer -----------------------------------------------------------------------
    public const string CustomerCreated = "bank.customer.created.v1";
    public const string CustomerUpdated = "bank.customer.updated.v1";

    // ---- Account ------------------------------------------------------------------------
    public const string AccountOpened = "bank.account.opened.v1";
    public const string AccountStatusChanged = "bank.account.status-changed.v1";
    public const string AccountBlocked = "bank.account.blocked.v1";

    // ---- Money movement -----------------------------------------------------------------
    public const string MoneyDeposited = "bank.money.deposited.v1";
    public const string MoneyWithdrawn = "bank.money.withdrawn.v1";
    public const string WithdrawalFailed = "bank.money.withdrawal-failed.v1";
    public const string TransferInitiated = "bank.transfer.initiated.v1";
    public const string TransferCompleted = "bank.transfer.completed.v1";
    public const string TransferFailed = "bank.transfer.failed.v1";
    public const string BalanceLow = "bank.balance.low.v1";

    // ---- Holds --------------------------------------------------------------------------
    public const string HoldPlaced = "bank.hold.placed.v1";
    public const string HoldReleased = "bank.hold.released.v1";
    public const string HoldCaptured = "bank.hold.captured.v1";

    // ---- Notification -------------------------------------------------------------------
    public const string NotificationRequested = "bank.notification.requested.v1";
    public const string NotificationSent = "bank.notification.sent.v1";
    public const string NotificationFailed = "bank.notification.failed.v1";

    // ---- Dead letter --------------------------------------------------------------------
    // One DLQ per CONSUMER GROUP, not per topic: the thing that failed is a consumer, and the
    // person triaging wants "everything the notification service could not handle" in one place.
    public const string DlqNotification = "bank.dlq.notification.v1";
    public const string DlqAudit = "bank.dlq.audit.v1";
    public const string DlqCustomer = "bank.dlq.customer.v1";
    public const string DlqLedger = "bank.dlq.ledger.v1";

    /// <summary>Consumer group ids. One group per service per concern.</summary>
    public static class ConsumerGroups
    {
        public const string Notification = "notification-service";
        public const string Audit = "audit-service";
        public const string Customer = "customer-service";
        public const string Ledger = "account-ledger-service";
    }
}

/// <summary>
/// The <c>EventType</c> string carried inside the envelope (topic name without the version suffix).
/// </summary>
public static class EventTypes
{
    public const string UserRegistered = "bank.identity.user-registered";
    public const string CustomerCreated = "bank.customer.created";
    public const string CustomerUpdated = "bank.customer.updated";
    public const string AccountOpened = "bank.account.opened";
    public const string AccountStatusChanged = "bank.account.status-changed";
    public const string AccountBlocked = "bank.account.blocked";
    public const string MoneyDeposited = "bank.money.deposited";
    public const string MoneyWithdrawn = "bank.money.withdrawn";
    public const string WithdrawalFailed = "bank.money.withdrawal-failed";
    public const string TransferInitiated = "bank.transfer.initiated";
    public const string TransferCompleted = "bank.transfer.completed";
    public const string TransferFailed = "bank.transfer.failed";
    public const string BalanceLow = "bank.balance.low";
    public const string HoldPlaced = "bank.hold.placed";
    public const string HoldReleased = "bank.hold.released";
    public const string HoldCaptured = "bank.hold.captured";
    public const string NotificationRequested = "bank.notification.requested";
    public const string NotificationSent = "bank.notification.sent";
    public const string NotificationFailed = "bank.notification.failed";
}
