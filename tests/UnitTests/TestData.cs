using AccountLedgerService.Domain.Accounts;
using AccountLedgerService.Domain.Transactions;
using Banking.SharedKernel;
using Posting = AccountLedgerService.Domain.Ledger.TransactionPosting;

namespace UnitTests;

/// <summary>
/// Builders that keep the tests readable.
/// </summary>
/// <remarks>
/// Note there is no mocking framework anywhere in the unit tests. The domain layer has no
/// dependencies to mock - even "now" arrives as a parameter. That is not an accident, it is the
/// payoff of keeping infrastructure out of the domain.
/// </remarks>
internal static class TestData
{
    public static readonly DateTime Now = new(2026, 7, 30, 12, 0, 0, DateTimeKind.Utc);

    public static Money Usd(decimal amount) => Money.Create(amount, Currency.Usd);

    public static Money Eur(decimal amount) => Money.Create(amount, Currency.Eur);

    public static BankAccount OpenActiveAccount(
        decimal openingBalance = 0m,
        Currency? currency = null,
        decimal overdraft = 0m,
        decimal lowBalanceThreshold = 0m,
        CustomerId? customerId = null)
    {
        var account = OpenPendingAccount(currency, overdraft, lowBalanceThreshold, customerId);
        account.Activate("test setup", Now);

        if (openingBalance > 0m)
        {
            var money = Money.Create(openingBalance, currency ?? Currency.Usd);
            _ = Posting.Deposit(account, Transaction(TransactionType.Deposit, money), money, Now);
        }

        account.ClearDomainEvents();
        return account;
    }

    public static BankAccount OpenPendingAccount(
        Currency? currency = null,
        decimal overdraft = 0m,
        decimal lowBalanceThreshold = 0m,
        CustomerId? customerId = null) =>
        BankAccount.Open(
            customerId ?? CustomerId.New(),
            AccountNumber.Generate("AM", Random.Shared.NextInt64(1, 999_999_999_999)),
            currency ?? Currency.Usd,
            overdraft > 0 ? OverdraftPolicy.Of(overdraft) : OverdraftPolicy.None,
            lowBalanceThreshold,
            Now);

    public static FinancialTransaction Transaction(
        TransactionType type,
        Money amount,
        AccountId? source = null,
        AccountId? destination = null,
        string? idempotencyKey = null) =>
        FinancialTransaction.Start(
            type,
            amount,
            source,
            destination,
            idempotencyKey ?? Guid.NewGuid().ToString("N"),
            correlationId: "test-correlation",
            reference: TransactionReference.For(type, Now),
            externalReference: null,
            nowUtc: Now);
}
