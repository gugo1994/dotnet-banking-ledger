using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Events;

/// <summary>
/// Internal domain events raised by the aggregates in this service.
/// </summary>
/// <remarks>
/// <para>These are <c>record</c>s: immutable, value-compared, purely data. That is what records
/// are for, and it makes them trivially safe to hand around and to assert on in tests.</para>
///
/// <para>They are NOT the Kafka contracts. The application layer translates each of these into a
/// versioned <c>Banking.EventContracts</c> integration event before it reaches the outbox.
/// The indirection is what lets the domain be refactored without a breaking wire change - and it
/// is where account numbers get masked.</para>
/// </remarks>
public sealed record AccountOpened(
    AccountId AccountId,
    CustomerId CustomerId,
    string AccountNumberMasked,
    string Currency,
    string Status,
    DateTime OccurredAtUtc) : IDomainEvent;

public sealed record AccountStatusChanged(
    AccountId AccountId,
    CustomerId CustomerId,
    string PreviousStatus,
    string NewStatus,
    string Reason,
    DateTime OccurredAtUtc) : IDomainEvent;

public sealed record MoneyDeposited(
    AccountId AccountId,
    CustomerId CustomerId,
    TransactionId TransactionId,
    decimal Amount,
    string Currency,
    decimal LedgerBalanceAfter,
    decimal AvailableBalanceAfter,
    DateTime OccurredAtUtc) : IDomainEvent;

public sealed record MoneyWithdrawn(
    AccountId AccountId,
    CustomerId CustomerId,
    TransactionId TransactionId,
    decimal Amount,
    string Currency,
    decimal LedgerBalanceAfter,
    decimal AvailableBalanceAfter,
    DateTime OccurredAtUtc) : IDomainEvent;

public sealed record WithdrawalRejected(
    AccountId AccountId,
    CustomerId CustomerId,
    TransactionId TransactionId,
    decimal Amount,
    string Currency,
    string FailureCode,
    string FailureDescription,
    DateTime OccurredAtUtc) : IDomainEvent;

/// <summary>
/// Raised when available balance crosses the account's threshold DOWNWARD.
/// </summary>
/// <remarks>
/// Edge-triggered, not level-triggered: without the "was above, is now below" check the customer
/// gets a low-balance SMS after every single purchase once they are poor, which is both annoying
/// and expensive. Crossing back up re-arms the alert.
/// </remarks>
public sealed record LowBalanceDetected(
    AccountId AccountId,
    CustomerId CustomerId,
    decimal AvailableBalance,
    decimal Threshold,
    string Currency,
    DateTime OccurredAtUtc) : IDomainEvent;

public sealed record HoldPlaced(
    AccountId AccountId,
    CustomerId CustomerId,
    HoldId HoldId,
    decimal Amount,
    string Currency,
    decimal AvailableBalanceAfter,
    DateTime? ExpiresAtUtc,
    string Reason,
    DateTime OccurredAtUtc) : IDomainEvent;

public sealed record HoldReleased(
    AccountId AccountId,
    CustomerId CustomerId,
    HoldId HoldId,
    decimal Amount,
    string Currency,
    decimal AvailableBalanceAfter,
    string Reason,
    DateTime OccurredAtUtc) : IDomainEvent;

public sealed record HoldCaptured(
    AccountId AccountId,
    CustomerId CustomerId,
    HoldId HoldId,
    TransactionId TransactionId,
    decimal Amount,
    string Currency,
    decimal LedgerBalanceAfter,
    decimal AvailableBalanceAfter,
    DateTime OccurredAtUtc) : IDomainEvent;

public sealed record TransferCompleted(
    TransactionId TransactionId,
    AccountId SourceAccountId,
    AccountId DestinationAccountId,
    CustomerId SourceCustomerId,
    CustomerId DestinationCustomerId,
    decimal Amount,
    string Currency,
    decimal SourceBalanceAfter,
    decimal DestinationBalanceAfter,
    DateTime OccurredAtUtc) : IDomainEvent;

public sealed record TransferFailed(
    TransactionId TransactionId,
    AccountId SourceAccountId,
    AccountId DestinationAccountId,
    decimal Amount,
    string Currency,
    string FailureCode,
    string FailureDescription,
    DateTime OccurredAtUtc) : IDomainEvent;
