using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Application.Contracts;
using AccountLedgerService.Domain.Exceptions;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using Banking.SharedKernel;
using Microsoft.Extensions.Logging;

namespace AccountLedgerService.Application.Money;

/// <summary>
/// Credits an account.
/// </summary>
/// <remarks>
/// The full call chain for <c>POST /api/v1/accounts/{id}/deposits</c> is documented in
/// docs/22-route-walkthroughs.md. The shape below is the template every money-moving handler
/// follows:
/// <code>
///   retry policy
///     -> BEGIN transaction
///     -> SELECT ... FOR UPDATE on every account involved, in id order
///     -> domain validation + posting (balanced journal entry + balance update)
///     -> insert FinancialTransaction
///     -> insert outbox row(s) from the raised domain events
///     -> SaveChanges
///     -> COMMIT
/// </code>
/// </remarks>
public sealed class DepositHandler(
    IAccountRepository accounts,
    IJournalRepository journal,
    ITransactionRepository transactions,
    IUnitOfWork unitOfWork,
    IDomainEventDispatcher events,
    ITransactionRetryPolicy retryPolicy,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<DepositHandler> logger) : IDepositHandler
{
    public Task<TransactionResponse> HandleAsync(DepositCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        // The whole unit of work is retried, not just the commit: a serialization failure means
        // the reads were based on a snapshot that is no longer valid.
        return retryPolicy.ExecuteAsync(
            "deposit",
            ct => ExecuteAsync(command, ct),
            cancellationToken);
    }

    private async Task<TransactionResponse> ExecuteAsync(DepositCommand command, CancellationToken cancellationToken)
    {
        var money = Banking.SharedKernel.Money.Create(command.Amount, Currency.FromCode(command.Currency));
        var nowUtc = clock.UtcNow;

        using var activity = BankingTelemetry.StartActivity("ledger.deposit");
        activity?.SetTag("banking.account_id", command.AccountId.ToString());
        activity?.SetTag("banking.currency", command.Currency);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var account = await accounts.GetForUpdateAsync(command.AccountId, cancellationToken)
                      ?? throw new AccountNotFoundException(command.AccountId);

        EnsureOwnership(account.CustomerId);

        var financialTransaction = FinancialTransaction.Start(
            TransactionType.Deposit,
            money,
            sourceAccountId: null,          // cash comes from outside the bank
            destinationAccountId: account.Id,
            command.IdempotencyKey,
            command.CorrelationId,
            TransactionReference.For(TransactionType.Deposit, nowUtc),
            command.ExternalReference,
            nowUtc);

        financialTransaction.MarkProcessing(nowUtc);

        // One call produces BOTH the balanced journal entry and the balance change.
        var posting = TransactionPosting.Deposit(account, financialTransaction, money, nowUtc);

        financialTransaction.MarkCompleted(posting.JournalEntry.Id, nowUtc);

        journal.Add(posting.JournalEntry);
        transactions.Add(financialTransaction);

        // Outbox rows join the SAME transaction - this is the atomic bit of the outbox pattern.
        events.Dispatch(account.DomainEvents, command.CorrelationId);
        account.ClearDomainEvents();

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);

        stopwatch.Stop();
        BankingTelemetry.TransactionsCompleted.Add(1,
            new KeyValuePair<string, object?>("type", "deposit"),
            new KeyValuePair<string, object?>("currency", command.Currency));
        BankingTelemetry.TransactionDuration.Record(stopwatch.Elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>("type", "deposit"));

        logger.LogInformation(
            "Deposit {TransactionId} of {Amount} {Currency} to account {AccountId} completed",
            financialTransaction.Id, command.Amount, command.Currency, command.AccountId);

        return financialTransaction.ToResponse();
    }

    private void EnsureOwnership(CustomerId ownerCustomerId)
    {
        // A customer may only pay into their own account through this endpoint; staff acting on a
        // customer's behalf need an explicit permission. Transfers to third parties are a
        // different endpoint with a different rule.
        if (currentUser.IsAuthenticated && !currentUser.CanActOnBehalfOf(ownerCustomerId))
        {
            throw new AccountOwnershipException();
        }
    }
}
