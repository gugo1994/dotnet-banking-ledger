using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Exceptions;

/// <summary>
/// Every one of these derives from a <b>category</b> in Banking.SharedKernel
/// (NotFound / Conflict / BusinessRuleViolation / InputValidation / ForbiddenOperation).
/// The HTTP middleware maps the category to a status code, so the web layer never needs to
/// know these ledger-specific types exist.
/// </summary>
public sealed class AccountNotFoundException : NotFoundException
{
    public AccountNotFoundException(AccountId accountId)
        : base("account_not_found", $"Account {accountId} was not found.")
        => WithDetail("accountId", accountId.ToString());

    public AccountNotFoundException(string accountNumberMasked)
        : base("account_not_found", $"Account {accountNumberMasked} was not found.")
        => WithDetail("accountNumber", accountNumberMasked);
}

/// <summary>
/// The account exists but its status forbids this operation.
/// 409 rather than 403: the caller is authorised, the resource state is the problem.
/// </summary>
public sealed class AccountBlockedException : ConflictException
{
    public AccountBlockedException(AccountId accountId, string status, string operation)
        : base("account_not_operational",
               $"Account {accountId} is {status} and cannot perform '{operation}'.")
    {
        WithDetail("accountId", accountId.ToString());
        WithDetail("accountStatus", status);
        WithDetail("operation", operation);
    }
}

public sealed class InvalidAccountStatusTransitionException : ConflictException
{
    public InvalidAccountStatusTransitionException(AccountId accountId, string from, string to)
        : base("invalid_account_status_transition",
               $"Account {accountId} cannot move from {from} to {to}.")
    {
        WithDetail("accountId", accountId.ToString());
        WithDetail("from", from);
        WithDetail("to", to);
    }
}

/// <summary>
/// 422: the request is well formed and authorised, but the money is not there.
/// Carries the shortfall so the client can show "you need 12.34 more" without a second call.
/// </summary>
public sealed class InsufficientFundsException : BusinessRuleViolationException
{
    public InsufficientFundsException(AccountId accountId, Money requested, Money available)
        : base("insufficient_funds",
               $"Account {accountId} has {available} available but {requested} was requested.")
    {
        Requested = requested;
        Available = available;
        WithDetail("accountId", accountId.ToString());
        WithDetail("requestedAmount", requested.Amount);
        WithDetail("availableAmount", available.Amount);
        WithDetail("currency", requested.Currency.Code);
        WithDetail("shortfall", requested.Amount - available.Amount);
    }

    public Money Requested { get; }

    public Money Available { get; }
}

public sealed class SameAccountTransferException : BusinessRuleViolationException
{
    public SameAccountTransferException(AccountId accountId)
        : base("same_account_transfer", "Source and destination account must differ.")
        => WithDetail("accountId", accountId.ToString());
}

public sealed class AccountNotEmptyException : ConflictException
{
    public AccountNotEmptyException(AccountId accountId, Money balance)
        : base("account_not_empty",
               $"Account {accountId} still holds {balance} and cannot be closed.")
    {
        WithDetail("accountId", accountId.ToString());
        WithDetail("balance", balance.Amount);
    }
}

public sealed class NonPositiveAmountException : InputValidationException
{
    public NonPositiveAmountException(Money amount)
        : base("non_positive_amount", $"Amount must be greater than zero, got {amount}.")
        => WithDetail("amount", amount.Amount);
}
