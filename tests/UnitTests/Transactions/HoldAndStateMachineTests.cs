using AccountLedgerService.Domain.Exceptions;
using AccountLedgerService.Domain.Holds;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using Banking.SharedKernel;
using Xunit;

namespace UnitTests.Transactions;

public sealed class HoldTests
{
    [Fact]
    public void Placing_a_hold_reduces_available_balance_but_not_ledger_balance()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);

        var hold = TransactionPosting.PlaceHold(
            account, TestData.Usd(120m), "card authorisation", TestData.Now, TestData.Now.AddDays(7), "AUTH-99");

        Assert.Equal(TestData.Usd(500m), account.LedgerBalance); // nothing moved
        Assert.Equal(TestData.Usd(380m), account.AvailableBalance);
        Assert.Equal(HoldStatus.Active, hold.Status);
    }

    [Fact]
    public void A_hold_cannot_exceed_the_available_balance()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 100m);

        Assert.Throws<InsufficientFundsException>(() => TransactionPosting.PlaceHold(
            account, TestData.Usd(150m), "too big", TestData.Now, null, null));
    }

    [Fact]
    public void Holds_stack_and_are_all_deducted_from_available_balance()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);

        TransactionPosting.PlaceHold(account, TestData.Usd(100m), "a", TestData.Now, null, null);
        TransactionPosting.PlaceHold(account, TestData.Usd(150m), "b", TestData.Now, null, null);

        Assert.Equal(TestData.Usd(250m), account.HeldAmount);
        Assert.Equal(TestData.Usd(250m), account.AvailableBalance);
        Assert.Equal(account.HeldAmount, account.RecomputeHeldAmountFromHolds());
    }

    [Fact]
    public void A_withdrawal_cannot_dip_into_held_funds()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        TransactionPosting.PlaceHold(account, TestData.Usd(400m), "card auth", TestData.Now, null, null);
        var money = TestData.Usd(150m);

        Assert.Throws<InsufficientFundsException>(() => TransactionPosting.Withdraw(
            account, TestData.Transaction(TransactionType.Withdrawal, money), money, TestData.Now));
    }

    [Fact]
    public void Releasing_a_hold_returns_the_funds_and_writes_no_ledger_entry()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        var hold = TransactionPosting.PlaceHold(account, TestData.Usd(200m), "auth", TestData.Now, null, null);

        TransactionPosting.ReleaseHold(account, hold.Id, "merchant cancelled", TestData.Now);

        Assert.Equal(HoldStatus.Released, hold.Status);
        Assert.Equal(TestData.Usd(500m), account.AvailableBalance);
        Assert.Equal(TestData.Usd(500m), account.LedgerBalance);
    }

    [Fact]
    public void Capturing_a_hold_moves_the_money_and_writes_a_balanced_entry()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        var hold = TransactionPosting.PlaceHold(account, TestData.Usd(200m), "auth", TestData.Now, null, null);
        var transaction = TestData.Transaction(TransactionType.HoldCapture, TestData.Usd(200m), account.Id);

        var result = TransactionPosting.CaptureHold(account, transaction, hold.Id, TestData.Usd(200m), TestData.Now);

        Assert.Equal(HoldStatus.Captured, hold.Status);
        Assert.Equal(TestData.Usd(300m), account.LedgerBalance);
        Assert.Equal(TestData.Usd(300m), account.AvailableBalance);
        Assert.Equal(result.JournalEntry.TotalDebits, result.JournalEntry.TotalCredits);
    }

    [Fact]
    public void Capturing_less_than_was_held_releases_the_difference()
    {
        // The restaurant scenario: authorise 120, actually charge 104.
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        var hold = TransactionPosting.PlaceHold(account, TestData.Usd(120m), "restaurant", TestData.Now, null, null);
        var transaction = TestData.Transaction(TransactionType.HoldCapture, TestData.Usd(104m), account.Id);

        TransactionPosting.CaptureHold(account, transaction, hold.Id, TestData.Usd(104m), TestData.Now);

        Assert.Equal(TestData.Usd(396m), account.LedgerBalance);
        Assert.Equal(TestData.Usd(396m), account.AvailableBalance); // the extra 16 is spendable again
        Assert.True(account.HeldAmount.IsZero);
    }

    [Fact]
    public void Capturing_more_than_was_held_is_rejected()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        var hold = TransactionPosting.PlaceHold(account, TestData.Usd(100m), "auth", TestData.Now, null, null);
        var transaction = TestData.Transaction(TransactionType.HoldCapture, TestData.Usd(101m), account.Id);

        Assert.Throws<InsufficientFundsException>(() => TransactionPosting.CaptureHold(
            account, transaction, hold.Id, TestData.Usd(101m), TestData.Now));
    }

    [Fact]
    public void A_hold_can_only_be_resolved_once()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        var hold = TransactionPosting.PlaceHold(account, TestData.Usd(100m), "auth", TestData.Now, null, null);
        TransactionPosting.ReleaseHold(account, hold.Id, "cancelled", TestData.Now);

        Assert.Throws<InvalidHoldStateException>(() =>
            TransactionPosting.ReleaseHold(account, hold.Id, "again", TestData.Now));
        Assert.Throws<InvalidHoldStateException>(() => TransactionPosting.CaptureHold(
            account, TestData.Transaction(TransactionType.HoldCapture, TestData.Usd(100m)), hold.Id, TestData.Usd(100m), TestData.Now));
    }

    [Fact]
    public void Releasing_an_unknown_hold_reports_not_found()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);

        Assert.Throws<HoldNotFoundException>(() =>
            TransactionPosting.ReleaseHold(account, HoldId.New(), "?", TestData.Now));
    }
}

public sealed class TransactionStateMachineTests
{
    [Theory]
    [InlineData(TransactionStatus.Pending, TransactionStatus.Processing)]
    [InlineData(TransactionStatus.Pending, TransactionStatus.Failed)]
    [InlineData(TransactionStatus.Pending, TransactionStatus.Cancelled)]
    [InlineData(TransactionStatus.Processing, TransactionStatus.Completed)]
    [InlineData(TransactionStatus.Processing, TransactionStatus.Failed)]
    [InlineData(TransactionStatus.Completed, TransactionStatus.Reversed)]
    public void Allowed_transitions(TransactionStatus from, TransactionStatus to) =>
        Assert.True(TransactionStateMachine.CanTransition(from, to));

    [Theory]
    [InlineData(TransactionStatus.Pending, TransactionStatus.Completed)]   // must go via Processing
    [InlineData(TransactionStatus.Completed, TransactionStatus.Failed)]    // money already moved
    [InlineData(TransactionStatus.Failed, TransactionStatus.Pending)]      // a retry is a NEW transaction
    [InlineData(TransactionStatus.Reversed, TransactionStatus.Completed)]
    [InlineData(TransactionStatus.Cancelled, TransactionStatus.Processing)]
    [InlineData(TransactionStatus.Processing, TransactionStatus.Cancelled)]
    public void Forbidden_transitions(TransactionStatus from, TransactionStatus to) =>
        Assert.False(TransactionStateMachine.CanTransition(from, to));

    [Fact]
    public void Every_status_appears_in_the_transition_table()
    {
        // Guards against adding an enum member and forgetting the machine.
        foreach (var status in Enum.GetValues<TransactionStatus>())
        {
            Assert.True(TransactionStateMachine.Transitions.ContainsKey(status), $"{status} is missing");
        }
    }

    [Theory]
    [InlineData(TransactionStatus.Failed)]
    [InlineData(TransactionStatus.Reversed)]
    [InlineData(TransactionStatus.Cancelled)]
    public void Terminal_states_have_no_outgoing_edges(TransactionStatus status) =>
        Assert.True(TransactionStateMachine.IsTerminal(status));

    [Fact]
    public void The_aggregate_refuses_an_illegal_transition()
    {
        var transaction = TestData.Transaction(TransactionType.Withdrawal, TestData.Usd(10m));

        var ex = Assert.Throws<InvalidTransactionStateException>(
            () => transaction.MarkCompleted(JournalEntryId.New(), TestData.Now));

        Assert.Equal("invalid_transaction_state", ex.ErrorCode);
        Assert.Equal(TransactionStatus.Pending, transaction.Status);
    }

    [Fact]
    public void A_completed_transaction_records_when_and_which_entry_booked_it()
    {
        var transaction = TestData.Transaction(TransactionType.Deposit, TestData.Usd(10m));
        var entryId = JournalEntryId.New();

        transaction.MarkProcessing(TestData.Now);
        transaction.MarkCompleted(entryId, TestData.Now);

        Assert.Equal(TransactionStatus.Completed, transaction.Status);
        Assert.Equal(entryId, transaction.JournalEntryId);
        Assert.Equal(TestData.Now, transaction.CompletedAtUtc);
    }

    [Fact]
    public void A_failed_transaction_keeps_the_reason_but_has_no_journal_entry()
    {
        var transaction = TestData.Transaction(TransactionType.Withdrawal, TestData.Usd(10m));

        transaction.MarkProcessing(TestData.Now);
        transaction.MarkFailed("insufficient_funds", "Balance too low.", TestData.Now);

        Assert.Equal(TransactionStatus.Failed, transaction.Status);
        Assert.Equal("insufficient_funds", transaction.FailureCode);
        Assert.Null(transaction.JournalEntryId);
    }

    [Fact]
    public void A_transaction_amount_must_be_positive()
    {
        Assert.Throws<NonPositiveAmountException>(() =>
            TestData.Transaction(TransactionType.Deposit, TestData.Usd(0m)));
    }
}

public sealed class ReversalTests
{
    [Fact]
    public void A_reversal_restores_the_balance_via_compensating_entries()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        var original = TestData.Transaction(TransactionType.Withdrawal, TestData.Usd(200m), account.Id);
        var posted = TransactionPosting.Withdraw(account, original, TestData.Usd(200m), TestData.Now);
        Assert.Equal(TestData.Usd(300m), account.LedgerBalance);

        var reversalTransaction = TestData.Transaction(TransactionType.Reversal, TestData.Usd(200m), account.Id);
        var reversal = TransactionPosting.Reverse(
            posted.JournalEntry,
            reversalTransaction,
            new Dictionary<AccountId, AccountLedgerService.Domain.Accounts.BankAccount> { [account.Id] = account },
            "ATM dispensed nothing",
            TestData.Now);

        Assert.Equal(TestData.Usd(500m), account.LedgerBalance);
        Assert.Equal(posted.JournalEntry.Id, reversal.JournalEntry.ReversesJournalEntryId);
        Assert.Equal(reversal.JournalEntry.TotalDebits, reversal.JournalEntry.TotalCredits);
    }

    [Fact]
    public void A_reversal_works_even_when_the_account_has_since_been_blocked()
    {
        var account = TestData.OpenActiveAccount(openingBalance: 500m);
        var original = TestData.Transaction(TransactionType.Withdrawal, TestData.Usd(200m), account.Id);
        var posted = TransactionPosting.Withdraw(account, original, TestData.Usd(200m), TestData.Now);
        account.Block("fraud", TestData.Now);

        _ = TransactionPosting.Reverse(
            posted.JournalEntry,
            TestData.Transaction(TransactionType.Reversal, TestData.Usd(200m), account.Id),
            new Dictionary<AccountId, AccountLedgerService.Domain.Accounts.BankAccount> { [account.Id] = account },
            "fraudulent withdrawal",
            TestData.Now);

        Assert.Equal(TestData.Usd(500m), account.LedgerBalance);
    }
}
