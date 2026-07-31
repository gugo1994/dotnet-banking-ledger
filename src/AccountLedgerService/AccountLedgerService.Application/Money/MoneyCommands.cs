using AccountLedgerService.Application.Contracts;
using Banking.SharedKernel;

namespace AccountLedgerService.Application.Money;

/// <summary>
/// Application commands.
/// </summary>
/// <remarks>
/// <para><b>Records</b>: an immutable description of an intent. Nothing here has behaviour or
/// identity, so a record is the right shape - and value equality makes them trivial to assert on.</para>
/// <para>Every command carries <c>CorrelationId</c> and <c>IdempotencyKey</c> explicitly instead of
/// pulling them from an ambient HTTP context. That keeps the Application layer free of
/// ASP.NET Core, and it means a command replayed from a test or a script behaves identically.</para>
/// </remarks>
public sealed record DepositCommand(
    AccountId AccountId,
    decimal Amount,
    string Currency,
    string IdempotencyKey,
    string CorrelationId,
    string? ExternalReference,
    string? Description);

public sealed record WithdrawCommand(
    AccountId AccountId,
    decimal Amount,
    string Currency,
    string IdempotencyKey,
    string CorrelationId,
    string? ExternalReference,
    string? Description);

public sealed record TransferCommand(
    AccountId SourceAccountId,
    AccountId DestinationAccountId,
    decimal Amount,
    string Currency,
    string IdempotencyKey,
    string CorrelationId,
    string? Description);

public sealed record PlaceHoldCommand(
    AccountId AccountId,
    decimal Amount,
    string Currency,
    string Reason,
    DateTime? ExpiresAtUtc,
    string? ExternalReference,
    string IdempotencyKey,
    string CorrelationId);

public sealed record ReleaseHoldCommand(
    AccountId AccountId,
    HoldId HoldId,
    string Reason,
    string IdempotencyKey,
    string CorrelationId);

public sealed record CaptureHoldCommand(
    AccountId AccountId,
    HoldId HoldId,
    decimal Amount,
    string Currency,
    string IdempotencyKey,
    string CorrelationId);

public sealed record OpenAccountCommand(
    CustomerId CustomerId,
    string Currency,
    decimal OverdraftLimit,
    decimal LowBalanceThreshold,
    bool ActivateImmediately,
    string IdempotencyKey,
    string CorrelationId);

public sealed record ChangeAccountStatusCommand(
    AccountId AccountId,
    string TargetStatus,
    string Reason,
    string CorrelationId);

/// <summary>Use-case interfaces. One per operation - no god "IBankingService".</summary>
public interface IDepositHandler
{
    Task<TransactionResponse> HandleAsync(DepositCommand command, CancellationToken cancellationToken);
}

public interface IWithdrawHandler
{
    Task<TransactionResponse> HandleAsync(WithdrawCommand command, CancellationToken cancellationToken);
}

public interface ITransferHandler
{
    Task<TransactionResponse> HandleAsync(TransferCommand command, CancellationToken cancellationToken);
}

public interface IPlaceHoldHandler
{
    Task<HoldResponse> HandleAsync(PlaceHoldCommand command, CancellationToken cancellationToken);
}

public interface IReleaseHoldHandler
{
    Task<HoldResponse> HandleAsync(ReleaseHoldCommand command, CancellationToken cancellationToken);
}

public interface ICaptureHoldHandler
{
    Task<TransactionResponse> HandleAsync(CaptureHoldCommand command, CancellationToken cancellationToken);
}

public interface IOpenAccountHandler
{
    Task<AccountResponse> HandleAsync(OpenAccountCommand command, CancellationToken cancellationToken);
}

public interface IChangeAccountStatusHandler
{
    Task<AccountResponse> HandleAsync(ChangeAccountStatusCommand command, CancellationToken cancellationToken);
}
