using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Application.Contracts;
using AccountLedgerService.Application.Money;
using AccountLedgerService.Domain.Exceptions;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using Banking.SharedKernel;
using Microsoft.Extensions.Logging;

namespace AccountLedgerService.Application.Holds;

/// <summary>Reserves funds. No ledger posting - see <c>Hold</c> for why.</summary>
public sealed class PlaceHoldHandler(
    IAccountRepository accounts,
    IUnitOfWork unitOfWork,
    IDomainEventDispatcher events,
    ITransactionRetryPolicy retryPolicy,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<PlaceHoldHandler> logger) : IPlaceHoldHandler
{
    public Task<HoldResponse> HandleAsync(PlaceHoldCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return retryPolicy.ExecuteAsync("place_hold", ct => ExecuteAsync(command, ct), cancellationToken);
    }

    private async Task<HoldResponse> ExecuteAsync(PlaceHoldCommand command, CancellationToken cancellationToken)
    {
        var money = Banking.SharedKernel.Money.Create(command.Amount, Currency.FromCode(command.Currency));
        var nowUtc = clock.UtcNow;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var account = await accounts.GetForUpdateAsync(command.AccountId, cancellationToken)
                      ?? throw new AccountNotFoundException(command.AccountId);

        if (currentUser.IsAuthenticated && !currentUser.CanActOnBehalfOf(account.CustomerId))
        {
            throw new AccountOwnershipException();
        }

        var hold = TransactionPosting.PlaceHold(
            account, money, command.Reason, nowUtc, command.ExpiresAtUtc, command.ExternalReference);

        events.Dispatch(account.DomainEvents, command.CorrelationId);
        account.ClearDomainEvents();

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);

        logger.LogInformation("Hold {HoldId} for {Amount} {Currency} placed on {AccountId}",
            hold.Id, command.Amount, command.Currency, command.AccountId);

        return hold.ToResponse(account.AvailableBalance.Amount);
    }
}

public sealed class ReleaseHoldHandler(
    IAccountRepository accounts,
    IUnitOfWork unitOfWork,
    IDomainEventDispatcher events,
    ITransactionRetryPolicy retryPolicy,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<ReleaseHoldHandler> logger) : IReleaseHoldHandler
{
    public Task<HoldResponse> HandleAsync(ReleaseHoldCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return retryPolicy.ExecuteAsync("release_hold", ct => ExecuteAsync(command, ct), cancellationToken);
    }

    private async Task<HoldResponse> ExecuteAsync(ReleaseHoldCommand command, CancellationToken cancellationToken)
    {
        var nowUtc = clock.UtcNow;
        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var account = await accounts.GetForUpdateAsync(command.AccountId, cancellationToken)
                      ?? throw new AccountNotFoundException(command.AccountId);

        if (currentUser.IsAuthenticated && !currentUser.CanActOnBehalfOf(account.CustomerId))
        {
            throw new AccountOwnershipException();
        }

        var hold = TransactionPosting.ReleaseHold(account, command.HoldId, command.Reason, nowUtc);

        events.Dispatch(account.DomainEvents, command.CorrelationId);
        account.ClearDomainEvents();

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);

        logger.LogInformation("Hold {HoldId} released: {Reason}", hold.Id, command.Reason);
        return hold.ToResponse(account.AvailableBalance.Amount);
    }
}

/// <summary>Settles a hold: THIS is where the money finally moves and a journal entry appears.</summary>
public sealed class CaptureHoldHandler(
    IAccountRepository accounts,
    IJournalRepository journal,
    ITransactionRepository transactions,
    IUnitOfWork unitOfWork,
    IDomainEventDispatcher events,
    ITransactionRetryPolicy retryPolicy,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<CaptureHoldHandler> logger) : ICaptureHoldHandler
{
    public Task<TransactionResponse> HandleAsync(CaptureHoldCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return retryPolicy.ExecuteAsync("capture_hold", ct => ExecuteAsync(command, ct), cancellationToken);
    }

    private async Task<TransactionResponse> ExecuteAsync(CaptureHoldCommand command, CancellationToken cancellationToken)
    {
        var money = Banking.SharedKernel.Money.Create(command.Amount, Currency.FromCode(command.Currency));
        var nowUtc = clock.UtcNow;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var account = await accounts.GetForUpdateAsync(command.AccountId, cancellationToken)
                      ?? throw new AccountNotFoundException(command.AccountId);

        if (currentUser.IsAuthenticated && !currentUser.CanActOnBehalfOf(account.CustomerId))
        {
            throw new AccountOwnershipException();
        }

        var financialTransaction = FinancialTransaction.Start(
            TransactionType.HoldCapture, money, account.Id, null,
            command.IdempotencyKey, command.CorrelationId,
            TransactionReference.For(TransactionType.HoldCapture, nowUtc),
            externalReference: null, nowUtc);

        financialTransaction.AttachHold(command.HoldId);
        financialTransaction.MarkProcessing(nowUtc);

        var posting = TransactionPosting.CaptureHold(
            account, financialTransaction, command.HoldId, money, nowUtc);

        financialTransaction.MarkCompleted(posting.JournalEntry.Id, nowUtc);
        journal.Add(posting.JournalEntry);
        transactions.Add(financialTransaction);

        events.Dispatch(account.DomainEvents, command.CorrelationId);
        account.ClearDomainEvents();

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);

        BankingTelemetry.TransactionsCompleted.Add(1,
            new KeyValuePair<string, object?>("type", "hold_capture"),
            new KeyValuePair<string, object?>("currency", command.Currency));

        logger.LogInformation("Hold {HoldId} captured for {Amount} {Currency} (transaction {TransactionId})",
            command.HoldId, command.Amount, command.Currency, financialTransaction.Id);

        return financialTransaction.ToResponse();
    }
}
