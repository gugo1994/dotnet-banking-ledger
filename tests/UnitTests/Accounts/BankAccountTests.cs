using AccountLedgerService.Domain.Accounts;
using AccountLedgerService.Domain.Events;
using AccountLedgerService.Domain.Exceptions;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using Banking.SharedKernel;
using Xunit;

namespace UnitTests.Accounts;

public sealed class AccountLifecycleTests
{
    [Fact]
    public void A_new_account_starts_pending_activation_with_a_zero_balance()
    {
        var account = TestData.OpenPendingAccount();

        Assert.Equal(AccountStatus.PendingActivation, account.Status);
        Assert.True(account.LedgerBalance.IsZero);
        Assert.True(account.AvailableBalance.IsZero);
        Assert.Contains(account.DomainEvents, e => e is AccountOpened);
    }

    [Fact]
    public void An_account_that_is_not_active_refuses_every_money_movement()
    {
        var account = TestData.OpenPendingAccount();
        var money = TestData.Usd(50m);

        var ex = Assert.Throws<AccountBlockedException>(() =>
            TransactionPosting.Deposit(account, TestData.Transaction(TransactionType.Deposit, money), money, TestData.Now));

        Assert.Equal("account_not_operational", ex.ErrorCode);
    }

    [Fact]
    public void A_blocked_account_refuses_deposits_as_well_as_withdrawals()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        account.Block("AML review", TestData.Now);
        var money = TestData.Usd(10m);

        // Accepting funds into an account you cannot pay out of is worse than rejecting them.
        Assert.Throws<AccountBlockedException>(() =>
            TransactionPosting.Deposit(account, TestData.Transaction(TransactionType.Deposit, money), money, TestData.Now));
        Assert.Throws<AccountBlockedException>(() =>
            TransactionPosting.Withdraw(account, TestData.Transaction(TransactionType.Withdrawal, money), money, TestData.Now));
    }

    [Theory]
    [InlineData(AccountStatus.Closed)]
    public void Closed_is_terminal(AccountStatus _)
    {
        var account = TestData.OpenActiveAccount();
        account.Close("customer request", TestData.Now);

        Assert.Throws<InvalidAccountStatusTransitionException>(() => account.Activate("nope", TestData.Now));
        Assert.Throws<InvalidAccountStatusTransitionException>(() => account.Block("nope", TestData.Now));
        Assert.Throws<InvalidAccountStatusTransitionException>(() => account.Close("again", TestData.Now));
    }

    [Fact]
    public void An_account_holding_money_cannot_be_closed()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 0.01m);

        var ex = Assert.Throws<AccountNotEmptyException>(() => account.Close("customer request", TestData.Now));
        Assert.Equal("account_not_empty", ex.ErrorCode);
    }

    [Fact]
    public void An_account_with_an_active_hold_cannot_be_closed_even_at_zero_ledger_balance()
    {
        // An overdraft lets us reach ledger balance == 0 while a hold is still live, which is the
        // only way to exercise the hold branch of Close() independently of the balance branch.
        var account = TestData.OpenActiveAccount(overdraft: 500m);
        TransactionPosting.PlaceHold(account, TestData.Usd(100m), "card auth", TestData.Now, null, null);

        Assert.True(account.LedgerBalance.IsZero);
        Assert.Equal(TestData.Usd(100m), account.HeldAmount);

        var ex = Assert.Throws<AccountNotEmptyException>(() => account.Close("close", TestData.Now));
        Assert.Equal("account_not_empty", ex.ErrorCode);
    }

    [Fact]
    public void Blocking_then_unblocking_returns_the_account_to_service()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 100m);

        account.Block("fraud suspicion", TestData.Now);
        Assert.Equal(AccountStatus.Blocked, account.Status);
        Assert.NotNull(account.BlockedAtUtc);

        account.Unblock("cleared by compliance", TestData.Now);
        Assert.Equal(AccountStatus.Active, account.Status);
        Assert.Null(account.BlockedAtUtc);

        var money = TestData.Usd(10m);
        _ = TransactionPosting.Withdraw(account, TestData.Transaction(TransactionType.Withdrawal, money), money, TestData.Now);
        Assert.Equal(TestData.Usd(90m), account.LedgerBalance);
    }

    [Fact]
    public void Every_status_change_raises_an_auditable_event_with_the_reason()
    {
        var account = TestData.OpenActiveAccount();
        account.ClearDomainEvents();

        account.Block("court order 12345", TestData.Now);

        var evt = Assert.Single(account.DomainEvents.OfType<AccountStatusChanged>());
        Assert.Equal("Active", evt.PreviousStatus);
        Assert.Equal("Blocked", evt.NewStatus);
        Assert.Equal("court order 12345", evt.Reason);
    }
}

public sealed class WithdrawalRuleTests
{
    [Fact]
    public void A_withdrawal_within_the_balance_succeeds_and_posts_a_balanced_entry()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        var money = TestData.Usd(120m);

        var result = TransactionPosting.Withdraw(
            account, TestData.Transaction(TransactionType.Withdrawal, money), money, TestData.Now);

        Assert.Equal(TestData.Usd(380m), account.LedgerBalance);
        Assert.Equal(TestData.Usd(380m), account.AvailableBalance);
        Assert.Equal(result.JournalEntry.TotalDebits, result.JournalEntry.TotalCredits);
        Assert.Equal(TestData.Usd(-120m), result.JournalEntry.NetEffectOn(account.Id));
    }

    [Fact]
    public void A_withdrawal_above_the_available_balance_is_rejected_with_the_shortfall()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 100m);
        var money = TestData.Usd(100.01m);

        var ex = Assert.Throws<InsufficientFundsException>(() => TransactionPosting.Withdraw(
            account, TestData.Transaction(TransactionType.Withdrawal, money), money, TestData.Now));

        Assert.Equal(TestData.Usd(100m), ex.Available);
        Assert.Equal(0.01m, ex.Details["shortfall"]);
        Assert.Equal(TestData.Usd(100m), account.LedgerBalance); // nothing changed
    }

    [Fact]
    public void An_agreed_overdraft_extends_the_spending_ceiling_but_not_the_available_balance()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 100m, overdraft: 200m);

        Assert.Equal(TestData.Usd(100m), account.AvailableBalance);
        Assert.Equal(TestData.Usd(300m), account.SpendableBalance);

        var money = TestData.Usd(250m);
        _ = TransactionPosting.Withdraw(account, TestData.Transaction(TransactionType.Withdrawal, money), money, TestData.Now);

        Assert.Equal(TestData.Usd(-150m), account.LedgerBalance);
        Assert.Throws<InsufficientFundsException>(() => TransactionPosting.Withdraw(
            account, TestData.Transaction(TransactionType.Withdrawal, TestData.Usd(50.01m)), TestData.Usd(50.01m), TestData.Now));
    }

    [Fact]
    public void Withdrawing_in_the_wrong_currency_is_rejected()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        var money = TestData.Eur(10m);

        Assert.Throws<CurrencyMismatchException>(() => TransactionPosting.Withdraw(
            account, TestData.Transaction(TransactionType.Withdrawal, money), money, TestData.Now));
    }

    [Fact]
    public void A_zero_or_negative_amount_is_rejected()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);

        Assert.Throws<NonPositiveAmountException>(() => TransactionPosting.Withdraw(
            account, TestData.Transaction(TransactionType.Deposit, TestData.Usd(1m)), TestData.Usd(0m), TestData.Now));
        Assert.Throws<NonPositiveAmountException>(() => TransactionPosting.Withdraw(
            account, TestData.Transaction(TransactionType.Deposit, TestData.Usd(1m)), TestData.Usd(-5m), TestData.Now));
    }

    [Fact]
    public void Low_balance_is_reported_once_on_the_crossing_not_on_every_subsequent_debit()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 100m, lowBalanceThreshold: 50m);

        Withdraw(account, 60m); // 100 -> 40 : crosses the threshold
        Assert.Single(account.DomainEvents.OfType<LowBalanceDetected>());

        account.ClearDomainEvents();
        Withdraw(account, 10m); // 40 -> 30 : already below, no new alert
        Assert.Empty(account.DomainEvents.OfType<LowBalanceDetected>());

        static void Withdraw(BankAccount account, decimal amount)
        {
            var money = Money.Create(amount, Currency.Usd);
            _ = TransactionPosting.Withdraw(
                account, TestData.Transaction(TransactionType.Withdrawal, money), money, TestData.Now);
        }
    }
}

public sealed class TransferRuleTests
{
    [Fact]
    public void An_internal_transfer_conserves_money_exactly()
    {
        var source = TestData.OpenActiveAccount(openingBalance: 1000m);
        var destination = TestData.OpenActiveAccount(openingBalance: 250m);
        var totalBefore = source.LedgerBalance + destination.LedgerBalance;
        var money = TestData.Usd(300m);

        var result = TransactionPosting.Transfer(
            source, destination, TestData.Transaction(TransactionType.InternalTransfer, money), money, TestData.Now);

        Assert.Equal(TestData.Usd(700m), source.LedgerBalance);
        Assert.Equal(TestData.Usd(550m), destination.LedgerBalance);
        Assert.Equal(totalBefore, source.LedgerBalance + destination.LedgerBalance);

        // Both legs live in ONE journal entry, so the conservation is structural.
        Assert.Single(result.JournalEntry.Lines, l => l.Direction == PostingDirection.Debit);
        Assert.Single(result.JournalEntry.Lines, l => l.Direction == PostingDirection.Credit);
        Assert.Equal(result.JournalEntry.TotalDebits, result.JournalEntry.TotalCredits);
    }

    [Fact]
    public void A_transfer_to_the_same_account_is_rejected()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 1000m);
        var money = TestData.Usd(10m);

        Assert.Throws<SameAccountTransferException>(() => TransactionPosting.Transfer(
            account, account, TestData.Transaction(TransactionType.InternalTransfer, money), money, TestData.Now));
    }

    [Fact]
    public void A_transfer_between_different_currencies_is_rejected()
    {
        var source = TestData.OpenActiveAccount(openingBalance: 1000m);
        var destination = TestData.OpenActiveAccount(openingBalance: 0m, currency: Currency.Eur);
        var money = TestData.Usd(10m);

        Assert.Throws<CurrencyMismatchException>(() => TransactionPosting.Transfer(
            source, destination, TestData.Transaction(TransactionType.InternalTransfer, money), money, TestData.Now));
    }

    [Fact]
    public void A_transfer_leaves_both_accounts_untouched_when_the_source_lacks_funds()
    {
        var source = TestData.OpenActiveAccount(openingBalance: 50m);
        var destination = TestData.OpenActiveAccount(openingBalance: 10m);
        var money = TestData.Usd(80m);

        Assert.Throws<InsufficientFundsException>(() => TransactionPosting.Transfer(
            source, destination, TestData.Transaction(TransactionType.InternalTransfer, money), money, TestData.Now));

        Assert.Equal(TestData.Usd(50m), source.LedgerBalance);
        Assert.Equal(TestData.Usd(10m), destination.LedgerBalance);
    }

    [Fact]
    public void A_transfer_into_a_blocked_account_is_rejected_before_the_source_is_debited()
    {
        var source = TestData.OpenActiveAccount(openingBalance: 500m);
        var destination = TestData.OpenActiveAccount(openingBalance: 0m);
        destination.Block("frozen", TestData.Now);
        var money = TestData.Usd(100m);

        Assert.Throws<AccountBlockedException>(() => TransactionPosting.Transfer(
            source, destination, TestData.Transaction(TransactionType.InternalTransfer, money), money, TestData.Now));
        Assert.Equal(TestData.Usd(500m), source.LedgerBalance);
    }
}
