using AccountLedgerService.Application.Abstractions;
using AccountLedgerService.Application.Contracts;
using AccountLedgerService.Domain.Exceptions;
using Banking.SharedKernel;

namespace AccountLedgerService.Application.Queries;

/// <summary>
/// Read-side use cases.
/// </summary>
/// <remarks>
/// Queries deliberately do NOT take row locks and do NOT open explicit transactions: a balance
/// enquiry that blocks behind a withdrawal would make the whole system feel broken under load.
/// A read is a point-in-time snapshot and the response says so via <c>AsOfUtc</c>.
/// </remarks>
public interface ILedgerQueries
{
    Task<AccountResponse> GetAccountAsync(AccountId accountId, CancellationToken cancellationToken);

    Task<BalanceResponse> GetBalanceAsync(AccountId accountId, CancellationToken cancellationToken);

    Task<IReadOnlyList<AccountResponse>> ListAccountsForCustomerAsync(
        CustomerId customerId, CancellationToken cancellationToken);

    Task<Page<TransactionResponse>> GetTransactionsAsync(
        AccountId accountId, PageRequest page, CancellationToken cancellationToken);

    Task<TransactionResponse> GetTransactionAsync(TransactionId transactionId, CancellationToken cancellationToken);
}

public sealed class LedgerQueries(
    IAccountRepository accounts,
    ITransactionRepository transactions,
    ICurrentUser currentUser,
    IClock clock) : ILedgerQueries
{
    public async Task<AccountResponse> GetAccountAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        var account = await accounts.FindAsync(accountId, cancellationToken)
                      ?? throw new AccountNotFoundException(accountId);

        EnsureVisible(account.CustomerId);
        return account.ToResponse();
    }

    public async Task<BalanceResponse> GetBalanceAsync(AccountId accountId, CancellationToken cancellationToken)
    {
        var account = await accounts.FindAsync(accountId, cancellationToken)
                      ?? throw new AccountNotFoundException(accountId);

        EnsureVisible(account.CustomerId);
        return account.ToBalance(clock.UtcNow);
    }

    public async Task<IReadOnlyList<AccountResponse>> ListAccountsForCustomerAsync(
        CustomerId customerId, CancellationToken cancellationToken)
    {
        EnsureVisible(customerId);
        var list = await accounts.ListByCustomerAsync(customerId, cancellationToken);
        return list.Select(a => a.ToResponse()).ToArray();
    }

    public async Task<Page<TransactionResponse>> GetTransactionsAsync(
        AccountId accountId, PageRequest page, CancellationToken cancellationToken)
    {
        var account = await accounts.FindAsync(accountId, cancellationToken)
                      ?? throw new AccountNotFoundException(accountId);

        EnsureVisible(account.CustomerId);

        var result = await transactions.ListForAccountAsync(accountId, page, cancellationToken);
        return new Page<TransactionResponse>(
            result.Items.Select(t => t.ToResponse()).ToArray(),
            result.NextCursor);
    }

    public async Task<TransactionResponse> GetTransactionAsync(
        TransactionId transactionId, CancellationToken cancellationToken)
    {
        var transaction = await transactions.FindAsync(transactionId, cancellationToken)
                          ?? throw new TransactionNotFoundException(transactionId);

        // Ownership is derived from whichever account the transaction touched.
        var accountId = transaction.SourceAccountId ?? transaction.DestinationAccountId;
        if (accountId is { } id)
        {
            var account = await accounts.FindAsync(id, cancellationToken);
            if (account is not null)
            {
                EnsureVisible(account.CustomerId);
            }
        }

        return transaction.ToResponse();
    }

    private void EnsureVisible(CustomerId ownerCustomerId)
    {
        if (currentUser.IsAuthenticated && !currentUser.CanActOnBehalfOf(ownerCustomerId))
        {
            throw new AccountOwnershipException();
        }
    }
}

public sealed class TransactionNotFoundException : Banking.SharedKernel.NotFoundException
{
    public TransactionNotFoundException(TransactionId transactionId)
        : base("transaction_not_found", $"Transaction {transactionId} was not found.")
        => WithDetail("transactionId", transactionId.ToString());
}
