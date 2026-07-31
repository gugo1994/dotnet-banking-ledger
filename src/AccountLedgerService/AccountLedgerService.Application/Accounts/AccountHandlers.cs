using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Application.Contracts;
using AccountLedgerService.Application.Money;
using AccountLedgerService.Domain.Accounts;
using AccountLedgerService.Domain.Exceptions;
using Banking.SharedKernel;
using Microsoft.Extensions.Logging;

namespace AccountLedgerService.Application.Accounts;

/// <summary>Opens a new account for an existing, active customer.</summary>
/// <remarks>
/// The customer check reads the LOCAL <c>ICustomerDirectory</c> projection, not CustomerService
/// over HTTP - see the remarks on <see cref="ICustomerDirectory"/> for why.
/// </remarks>
public sealed class OpenAccountHandler(
    IAccountRepository accounts,
    ICustomerDirectory customers,
    IUnitOfWork unitOfWork,
    IDomainEventDispatcher events,
    ITransactionRetryPolicy retryPolicy,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<OpenAccountHandler> logger) : IOpenAccountHandler
{
    public Task<AccountResponse> HandleAsync(OpenAccountCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return retryPolicy.ExecuteAsync("open_account", ct => ExecuteAsync(command, ct), cancellationToken);
    }

    private async Task<AccountResponse> ExecuteAsync(OpenAccountCommand command, CancellationToken cancellationToken)
    {
        if (currentUser.IsAuthenticated && !currentUser.CanActOnBehalfOf(command.CustomerId))
        {
            throw new AccountOwnershipException();
        }

        var currency = Currency.FromCode(command.Currency);
        var nowUtc = clock.UtcNow;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        if (!await customers.ExistsAndIsActiveAsync(command.CustomerId, cancellationToken))
        {
            throw new CustomerNotKnownException(command.CustomerId);
        }

        // A PostgreSQL SEQUENCE, not MAX(id)+1: sequences are transaction-safe and never hand the
        // same value to two concurrent callers.
        var serial = await accounts.NextAccountSerialAsync(cancellationToken);

        var account = BankAccount.Open(
            command.CustomerId,
            AccountNumber.Generate("AM", serial),
            currency,
            command.OverdraftLimit > 0 ? OverdraftPolicy.Of(command.OverdraftLimit) : OverdraftPolicy.None,
            command.LowBalanceThreshold,
            nowUtc);

        if (command.ActivateImmediately)
        {
            account.Activate("opened via API", nowUtc);
        }

        accounts.Add(account);
        events.Dispatch(account.DomainEvents, command.CorrelationId);
        account.ClearDomainEvents();

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);

        logger.LogInformation("Account {AccountId} opened for customer {CustomerId} in {Currency}",
            account.Id, command.CustomerId, command.Currency);

        return account.ToResponse();
    }
}

/// <summary>Activates, blocks, unblocks or closes an account. Staff-only.</summary>
public sealed class ChangeAccountStatusHandler(
    IAccountRepository accounts,
    IUnitOfWork unitOfWork,
    IDomainEventDispatcher events,
    ITransactionRetryPolicy retryPolicy,
    IClock clock,
    ILogger<ChangeAccountStatusHandler> logger) : IChangeAccountStatusHandler
{
    public Task<AccountResponse> HandleAsync(ChangeAccountStatusCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return retryPolicy.ExecuteAsync("change_account_status", ct => ExecuteAsync(command, ct), cancellationToken);
    }

    private async Task<AccountResponse> ExecuteAsync(ChangeAccountStatusCommand command, CancellationToken cancellationToken)
    {
        var nowUtc = clock.UtcNow;
        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var account = await accounts.GetForUpdateAsync(command.AccountId, cancellationToken)
                      ?? throw new AccountNotFoundException(command.AccountId);

        // C#: switch on a parsed enum rather than on raw strings, so an unknown value is a single
        // explicit failure instead of silently matching nothing.
        if (!Enum.TryParse<AccountStatus>(command.TargetStatus, ignoreCase: true, out var target))
        {
            throw new InputValidationException("invalid_account_status",
                $"'{command.TargetStatus}' is not a valid account status. " +
                $"Valid values: {string.Join(", ", Enum.GetNames<AccountStatus>())}.");
        }

        switch (target)
        {
            case AccountStatus.Active when account.Status == AccountStatus.Blocked:
                account.Unblock(command.Reason, nowUtc);
                break;
            case AccountStatus.Active:
                account.Activate(command.Reason, nowUtc);
                break;
            case AccountStatus.Blocked:
                account.Block(command.Reason, nowUtc);
                break;
            case AccountStatus.Closed:
                account.Close(command.Reason, nowUtc);
                break;
            case AccountStatus.PendingActivation:
            default:
                throw new InvalidAccountStatusTransitionException(
                    account.Id, account.Status.ToString(), target.ToString());
        }

        events.Dispatch(account.DomainEvents, command.CorrelationId);
        account.ClearDomainEvents();

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);

        logger.LogInformation("Account {AccountId} moved to {Status}: {Reason}",
            account.Id, target, command.Reason);

        return account.ToResponse();
    }
}

public sealed class CustomerNotKnownException : Banking.SharedKernel.NotFoundException
{
    public CustomerNotKnownException(CustomerId customerId)
        : base("customer_not_known",
               $"Customer {customerId} is not known to the ledger service, or is not active. " +
               "Customer records arrive asynchronously; retry shortly after registration.")
        => WithDetail("customerId", customerId.ToString());
}
