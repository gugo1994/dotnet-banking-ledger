using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Application.Contracts;
using AccountLedgerService.Domain.Events;
using AccountLedgerService.Domain.Exceptions;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using Banking.SharedKernel;
using Microsoft.Extensions.Logging;

namespace AccountLedgerService.Application.Money;

/// <summary>
/// Debits an account, and - importantly - RECORDS THE REJECTION when it cannot.
/// </summary>
/// <remarks>
/// <para>A failed withdrawal is not a non-event. The customer must be told, fraud monitoring needs
/// the pattern of repeated failures, and support needs to answer "why was I declined at 14:02".
/// So the failure path opens a SECOND, independent transaction that persists a Failed
/// <see cref="FinancialTransaction"/> plus a <c>bank.money.withdrawal-failed.v1</c> outbox row,
/// then rethrows so the API still returns 422.</para>
/// <para>It has to be a second transaction: the first one is being rolled back precisely because
/// the rule was violated, so anything written inside it disappears with it.</para>
/// </remarks>
public sealed class WithdrawHandler(
    IAccountRepository accounts,
    IJournalRepository journal,
    ITransactionRepository transactions,
    IUnitOfWork unitOfWork,
    IDomainEventDispatcher events,
    ITransactionRetryPolicy retryPolicy,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<WithdrawHandler> logger) : IWithdrawHandler
{
    public Task<TransactionResponse> HandleAsync(WithdrawCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return retryPolicy.ExecuteAsync("withdraw", ct => ExecuteAsync(command, ct), cancellationToken);
    }

    private async Task<TransactionResponse> ExecuteAsync(WithdrawCommand command, CancellationToken cancellationToken)
    {
        var money = Banking.SharedKernel.Money.Create(command.Amount, Currency.FromCode(command.Currency));
        var nowUtc = clock.UtcNow;

        using var activity = BankingTelemetry.StartActivity("ledger.withdraw");
        activity?.SetTag("banking.account_id", command.AccountId.ToString());

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        FinancialTransaction financialTransaction;
        CustomerId ownerCustomerId;
        string accountNumberMasked;

        await using (var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken))
        {
            // FOR UPDATE. Without it, two concurrent withdrawals both read the same balance and
            // both succeed - the classic overdraw race. See IntegrationTests/ConcurrencyTests.
            var account = await accounts.GetForUpdateAsync(command.AccountId, cancellationToken)
                          ?? throw new AccountNotFoundException(command.AccountId);

            ownerCustomerId = account.CustomerId;
            accountNumberMasked = account.AccountNumberMasked;

            if (currentUser.IsAuthenticated && !currentUser.CanActOnBehalfOf(ownerCustomerId))
            {
                throw new AccountOwnershipException();
            }

            financialTransaction = FinancialTransaction.Start(
                TransactionType.Withdrawal, money, account.Id, null,
                command.IdempotencyKey, command.CorrelationId,
                TransactionReference.For(TransactionType.Withdrawal, nowUtc),
                command.ExternalReference, nowUtc);

            financialTransaction.MarkProcessing(nowUtc);

            PostingResult posting;
            try
            {
                posting = TransactionPosting.Withdraw(account, financialTransaction, money, nowUtc);
            }
            catch (DomainException ex)
            {
                // Roll back this transaction, then record the rejection in a fresh one.
                await transaction.DisposeAsync();
                await RecordRejectionAsync(command, money, financialTransaction, ownerCustomerId,
                    accountNumberMasked, ex, nowUtc, cancellationToken);
                throw;
            }

            financialTransaction.MarkCompleted(posting.JournalEntry.Id, nowUtc);
            journal.Add(posting.JournalEntry);
            transactions.Add(financialTransaction);

            events.Dispatch(account.DomainEvents, command.CorrelationId);
            account.ClearDomainEvents();

            await unitOfWork.SaveChangesAsync(cancellationToken);
            await unitOfWork.CommitAsync(cancellationToken);
        }

        stopwatch.Stop();
        BankingTelemetry.TransactionsCompleted.Add(1,
            new KeyValuePair<string, object?>("type", "withdrawal"),
            new KeyValuePair<string, object?>("currency", command.Currency));
        BankingTelemetry.TransactionDuration.Record(stopwatch.Elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>("type", "withdrawal"));

        logger.LogInformation("Withdrawal {TransactionId} of {Amount} {Currency} completed",
            financialTransaction.Id, command.Amount, command.Currency);

        return financialTransaction.ToResponse();
    }

    private async Task RecordRejectionAsync(
        WithdrawCommand command,
        Banking.SharedKernel.Money money,
        FinancialTransaction attempted,
        CustomerId customerId,
        string accountNumberMasked,
        DomainException failure,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        BankingTelemetry.TransactionsFailed.Add(1,
            new KeyValuePair<string, object?>("type", "withdrawal"),
            new KeyValuePair<string, object?>("failure_code", failure.ErrorCode));

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var failed = FinancialTransaction.Start(
            TransactionType.Withdrawal, money, command.AccountId, null,
            command.IdempotencyKey, command.CorrelationId, attempted.Reference,
            command.ExternalReference, nowUtc);

        failed.MarkProcessing(nowUtc);
        failed.MarkFailed(failure.ErrorCode, failure.Message, nowUtc);
        transactions.Add(failed);

        events.Dispatch(
            [new WithdrawalRejected(
                command.AccountId, customerId, failed.Id,
                money.Amount, money.Currency.Code,
                failure.ErrorCode, failure.Message, nowUtc)],
            command.CorrelationId);

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);

        logger.LogWarning("Withdrawal rejected for {AccountNumber}: {FailureCode}",
            accountNumberMasked, failure.ErrorCode);
    }
}
