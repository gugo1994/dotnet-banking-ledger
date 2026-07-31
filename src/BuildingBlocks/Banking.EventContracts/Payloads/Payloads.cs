namespace Banking.EventContracts;

/// <summary>
/// The payload records.
/// </summary>
/// <remarks>
/// <para><b>Primitives only.</b> No <c>Money</c>, no <c>AccountId</c>, no domain enum. Two reasons:
/// a consumer in another language must be able to read these, and a refactor of the domain must
/// never become an accidental breaking wire change. Amounts travel as
/// <c>decimal</c> + ISO currency string, ids as strings.</para>
///
/// <para><b>Masked account numbers only.</b> A full account number on a Kafka topic is readable by
/// every consumer, every replica, every backup and every developer with topic access. The
/// correlation handle is the opaque account id; the human-readable form is always masked.</para>
///
/// <para><b>Schema evolution rule:</b> you may ADD an optional (nullable, defaulted) property and
/// bump <c>EventVersion</c>. You may NOT remove, rename, or change the type of an existing one -
/// that is a new topic. See docs/07-kafka-events.md and ADR-0006.</para>
/// </remarks>
public sealed record UserRegisteredPayload(
    string UserId,
    string CustomerId,
    string Email,
    string EmailMasked,
    string FirstName,
    string LastName,
    string? Phone,
    string Role,
    DateTime RegisteredAtUtc);

public sealed record CustomerCreatedPayload(
    string CustomerId,
    string FirstName,
    string LastName,
    string EmailMasked,
    string? PhoneMasked,
    string Status,
    DateTime CreatedAtUtc);

public sealed record CustomerUpdatedPayload(
    string CustomerId,
    string FirstName,
    string LastName,
    string EmailMasked,
    string? PhoneMasked,
    string Status,
    DateTime UpdatedAtUtc);

public sealed record AccountOpenedPayload(
    string AccountId,
    string CustomerId,
    string AccountNumberMasked,
    string Currency,
    string Status,
    decimal OverdraftLimit,
    DateTime OpenedAtUtc);

public sealed record AccountStatusChangedPayload(
    string AccountId,
    string CustomerId,
    string AccountNumberMasked,
    string PreviousStatus,
    string NewStatus,
    string Reason,
    DateTime ChangedAtUtc);

public sealed record MoneyDepositedPayload(
    string TransactionId,
    string AccountId,
    string CustomerId,
    string AccountNumberMasked,
    decimal Amount,
    string Currency,
    decimal LedgerBalanceAfter,
    decimal AvailableBalanceAfter,
    string Reference,
    DateTime PostedAtUtc);

public sealed record MoneyWithdrawnPayload(
    string TransactionId,
    string AccountId,
    string CustomerId,
    string AccountNumberMasked,
    decimal Amount,
    string Currency,
    decimal LedgerBalanceAfter,
    decimal AvailableBalanceAfter,
    string Reference,
    DateTime PostedAtUtc);

public sealed record WithdrawalFailedPayload(
    string TransactionId,
    string AccountId,
    string CustomerId,
    string AccountNumberMasked,
    decimal Amount,
    string Currency,
    string FailureCode,
    string FailureDescription,
    DateTime FailedAtUtc);

public sealed record TransferInitiatedPayload(
    string TransactionId,
    string SourceAccountId,
    string DestinationAccountId,
    decimal Amount,
    string Currency,
    string Reference,
    DateTime InitiatedAtUtc);

public sealed record TransferCompletedPayload(
    string TransactionId,
    string SourceAccountId,
    string DestinationAccountId,
    string SourceCustomerId,
    string DestinationCustomerId,
    string SourceAccountNumberMasked,
    string DestinationAccountNumberMasked,
    decimal Amount,
    string Currency,
    decimal SourceBalanceAfter,
    decimal DestinationBalanceAfter,
    string Reference,
    DateTime CompletedAtUtc);

public sealed record TransferFailedPayload(
    string TransactionId,
    string SourceAccountId,
    string DestinationAccountId,
    string SourceCustomerId,
    decimal Amount,
    string Currency,
    string FailureCode,
    string FailureDescription,
    DateTime FailedAtUtc);

public sealed record BalanceLowPayload(
    string AccountId,
    string CustomerId,
    string AccountNumberMasked,
    decimal AvailableBalance,
    decimal Threshold,
    string Currency,
    DateTime DetectedAtUtc);

public sealed record HoldPlacedPayload(
    string HoldId,
    string AccountId,
    string CustomerId,
    string AccountNumberMasked,
    decimal Amount,
    string Currency,
    decimal AvailableBalanceAfter,
    string Reason,
    DateTime? ExpiresAtUtc,
    DateTime PlacedAtUtc);

public sealed record HoldReleasedPayload(
    string HoldId,
    string AccountId,
    string CustomerId,
    string AccountNumberMasked,
    decimal Amount,
    string Currency,
    decimal AvailableBalanceAfter,
    string Reason,
    DateTime ReleasedAtUtc);

public sealed record HoldCapturedPayload(
    string HoldId,
    string AccountId,
    string CustomerId,
    string AccountNumberMasked,
    string TransactionId,
    decimal Amount,
    string Currency,
    decimal LedgerBalanceAfter,
    decimal AvailableBalanceAfter,
    DateTime CapturedAtUtc);

public sealed record NotificationSentPayload(
    string NotificationId,
    string CustomerId,
    string Channel,
    string NotificationType,
    string RecipientMasked,
    DateTime SentAtUtc);

public sealed record NotificationFailedPayload(
    string NotificationId,
    string CustomerId,
    string Channel,
    string NotificationType,
    string RecipientMasked,
    string FailureCode,
    string FailureReason,
    int AttemptCount,
    bool WillRetry,
    DateTime FailedAtUtc);
