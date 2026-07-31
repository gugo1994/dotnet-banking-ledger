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
/// Moves money between two accounts of this bank, atomically.
/// </summary>
/// <remarks>
/// <para><b>Why both legs stay in one service and one transaction.</b> Splitting debit and credit
/// across two services would need a saga: debit, publish, credit, and a compensating credit when
/// the second leg fails. Between those steps the money exists nowhere, the customer can see it
/// missing, and the compensation itself can fail. A single PostgreSQL transaction gives real
/// atomicity for free. This is the central reason accounts and the ledger share a bounded context
/// (ADR-0003).</para>
///
/// <para><b>Deadlock avoidance by lock ordering.</b> Alice->Bob and Bob->Alice arriving together
/// would deadlock if each locked its own source first. Locking in ascending account-id order makes
/// both transactions request the same row first, so one simply waits. PostgreSQL would detect and
/// kill a deadlock anyway, but a killed transaction is a failed customer payment.</para>
/// </remarks>
public sealed class TransferHandler(
    IAccountRepository accounts,
    IJournalRepository journal,
    ITransactionRepository transactions,
    IUnitOfWork unitOfWork,
    IDomainEventDispatcher events,
    ITransactionRetryPolicy retryPolicy,
    ICurrentUser currentUser,
    IClock clock,
    ILogger<TransferHandler> logger) : ITransferHandler
{
    public Task<TransactionResponse> HandleAsync(TransferCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.SourceAccountId == command.DestinationAccountId)
        {
            throw new SameAccountTransferException(command.SourceAccountId);
        }

        return retryPolicy.ExecuteAsync("transfer", ct => ExecuteAsync(command, ct), cancellationToken);
    }

    private async Task<TransactionResponse> ExecuteAsync(TransferCommand command, CancellationToken cancellationToken)
    {
        var money = Banking.SharedKernel.Money.Create(command.Amount, Currency.FromCode(command.Currency));
        var nowUtc = clock.UtcNow;

        using var activity = BankingTelemetry.StartActivity("ledger.transfer");
        activity?.SetTag("banking.source_account_id", command.SourceAccountId.ToString());
        activity?.SetTag("banking.destination_account_id", command.DestinationAccountId.ToString());

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        FinancialTransaction financialTransaction;

        await using (var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken))
        {
            // Deterministic lock order - the repository sorts by id before issuing FOR UPDATE.
            var locked = await accounts.GetForUpdateAsync(
                [command.SourceAccountId, command.DestinationAccountId], cancellationToken);

            var source = locked.FirstOrDefault(a => a.Id == command.SourceAccountId)
                         ?? throw new AccountNotFoundException(command.SourceAccountId);
            var destination = locked.FirstOrDefault(a => a.Id == command.DestinationAccountId)
                              ?? throw new AccountNotFoundException(command.DestinationAccountId);

            if (currentUser.IsAuthenticated && !currentUser.CanActOnBehalfOf(source.CustomerId))
            {
                throw new AccountOwnershipException();
            }

            financialTransaction = FinancialTransaction.Start(
                TransactionType.InternalTransfer, money, source.Id, destination.Id,
                command.IdempotencyKey, command.CorrelationId,
                TransactionReference.For(TransactionType.InternalTransfer, nowUtc),
                externalReference: null, nowUtc);

            financialTransaction.MarkProcessing(nowUtc);

            PostingResult posting;
            try
            {
                posting = TransactionPosting.Transfer(source, destination, financialTransaction, money, nowUtc);
            }
            catch (DomainException ex)
            {
                await transaction.DisposeAsync();
                await RecordFailureAsync(command, money, financialTransaction, source.CustomerId, ex, nowUtc, cancellationToken);
                throw;
            }

            financialTransaction.MarkCompleted(posting.JournalEntry.Id, nowUtc);
            journal.Add(posting.JournalEntry);
            transactions.Add(financialTransaction);

            events.Dispatch(source.DomainEvents, command.CorrelationId);
            events.Dispatch(destination.DomainEvents, command.CorrelationId);
            source.ClearDomainEvents();
            destination.ClearDomainEvents();

            await unitOfWork.SaveChangesAsync(cancellationToken);
            await unitOfWork.CommitAsync(cancellationToken);
        }

        stopwatch.Stop();
        BankingTelemetry.TransactionsCompleted.Add(1,
            new KeyValuePair<string, object?>("type", "transfer"),
            new KeyValuePair<string, object?>("currency", command.Currency));
        BankingTelemetry.TransactionDuration.Record(stopwatch.Elapsed.TotalMilliseconds,
            new KeyValuePair<string, object?>("type", "transfer"));

        logger.LogInformation("Transfer {TransactionId} of {Amount} {Currency} completed",
            financialTransaction.Id, command.Amount, command.Currency);

        return financialTransaction.ToResponse();
    }

    private async Task RecordFailureAsync(
        TransferCommand command,
        Banking.SharedKernel.Money money,
        FinancialTransaction attempted,
        CustomerId sourceCustomerId,
        DomainException failure,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        BankingTelemetry.TransactionsFailed.Add(1,
            new KeyValuePair<string, object?>("type", "transfer"),
            new KeyValuePair<string, object?>("failure_code", failure.ErrorCode));

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var failed = FinancialTransaction.Start(
            TransactionType.InternalTransfer, money, command.SourceAccountId, command.DestinationAccountId,
            command.IdempotencyKey, command.CorrelationId, attempted.Reference, null, nowUtc);

        failed.MarkProcessing(nowUtc);
        failed.MarkFailed(failure.ErrorCode, failure.Message, nowUtc);
        transactions.Add(failed);

        events.Dispatch(
            [new TransferFailed(
                failed.Id, command.SourceAccountId, command.DestinationAccountId,
                money.Amount, money.Currency.Code, failure.ErrorCode, failure.Message, nowUtc)],
            command.CorrelationId);

        await unitOfWork.SaveChangesAsync(cancellationToken);
        await unitOfWork.CommitAsync(cancellationToken);

        logger.LogWarning("Transfer rejected: {FailureCode} (customer {CustomerId})",
            failure.ErrorCode, sourceCustomerId);
    }
}
