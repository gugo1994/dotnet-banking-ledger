using AccountLedgerService.Domain.Exceptions;
using AccountLedgerService.Domain.Ledger;
using AccountLedgerService.Domain.Transactions;
using Banking.SharedKernel;
using Xunit;

namespace UnitTests.Ledger;

public sealed class JournalEntryTests
{
    private static readonly DateTime Now = TestData.Now;

    private static JournalEntry Entry(
        params (PostingAccount Account, PostingDirection Direction, Money Amount)[] postings) =>
        JournalEntry.Create(
            TransactionId.New(), "TRF-20260730-ABCDEF", "test entry", Now, Now, postings);

    [Fact]
    public void A_balanced_entry_is_accepted_and_reports_its_totals()
    {
        var accountId = AccountId.New();

        var entry = Entry(
            (PostingAccount.Cash(), PostingDirection.Debit, TestData.Usd(100m)),
            (PostingAccount.CustomerDeposit(accountId), PostingDirection.Credit, TestData.Usd(100m)));

        Assert.Equal(TestData.Usd(100m), entry.TotalDebits);
        Assert.Equal(TestData.Usd(100m), entry.TotalCredits);
        Assert.Equal(2, entry.Lines.Count);
        Assert.Equal([0, 1], entry.Lines.Select(l => l.Sequence));
    }

    [Fact]
    public void An_unbalanced_entry_cannot_be_constructed_at_all()
    {
        var ex = Assert.Throws<UnbalancedJournalEntryException>(() => Entry(
            (PostingAccount.Cash(), PostingDirection.Debit, TestData.Usd(100m)),
            (PostingAccount.CustomerDeposit(AccountId.New()), PostingDirection.Credit, TestData.Usd(90m))));

        Assert.Equal("unbalanced_journal_entry", ex.ErrorCode);
    }

    [Fact]
    public void Mixing_currencies_within_one_entry_is_rejected()
    {
        Assert.Throws<CurrencyMismatchException>(() => Entry(
            (PostingAccount.Cash(), PostingDirection.Debit, TestData.Usd(100m)),
            (PostingAccount.CustomerDeposit(AccountId.New()), PostingDirection.Credit, TestData.Eur(100m))));
    }

    [Fact]
    public void A_single_line_entry_is_rejected_because_it_cannot_be_double_entry()
    {
        Assert.Throws<UnbalancedJournalEntryException>(() =>
            Entry((PostingAccount.Cash(), PostingDirection.Debit, TestData.Usd(100m))));
    }

    [Fact]
    public void A_zero_total_entry_is_rejected()
    {
        // Both lines would have to be zero, and a zero ledger line is refused first.
        Assert.Throws<NonPositiveLedgerAmountException>(() => Entry(
            (PostingAccount.Cash(), PostingDirection.Debit, TestData.Usd(0m)),
            (PostingAccount.CustomerDeposit(AccountId.New()), PostingDirection.Credit, TestData.Usd(0m))));
    }

    [Fact]
    public void Multi_line_entries_balance_across_more_than_two_postings()
    {
        var customer = AccountId.New();

        var entry = Entry(
            (PostingAccount.CustomerDeposit(customer), PostingDirection.Debit, TestData.Usd(102m)),
            (PostingAccount.Cash(), PostingDirection.Credit, TestData.Usd(100m)),
            (PostingAccount.FeeIncome(), PostingDirection.Credit, TestData.Usd(2m)));

        Assert.Equal(entry.TotalDebits, entry.TotalCredits);
        Assert.Equal(TestData.Usd(-102m), entry.NetEffectOn(customer));
    }

    [Fact]
    public void Ledger_line_amounts_must_be_positive_the_sign_lives_in_the_direction()
    {
        Assert.Throws<NonPositiveLedgerAmountException>(() => Entry(
            (PostingAccount.Cash(), PostingDirection.Debit, TestData.Usd(-100m)),
            (PostingAccount.CustomerDeposit(AccountId.New()), PostingDirection.Credit, TestData.Usd(-100m))));
    }

    [Fact]
    public void NetEffectOn_treats_a_credit_to_a_customer_account_as_an_increase()
    {
        var accountId = AccountId.New();

        var entry = Entry(
            (PostingAccount.Cash(), PostingDirection.Debit, TestData.Usd(250m)),
            (PostingAccount.CustomerDeposit(accountId), PostingDirection.Credit, TestData.Usd(250m)));

        // A customer deposit account is a LIABILITY of the bank: credit == customer has more money.
        Assert.Equal(TestData.Usd(250m), entry.NetEffectOn(accountId));
        Assert.Equal(TestData.Usd(0m), entry.NetEffectOn(AccountId.New()));
    }

    [Fact]
    public void A_reversal_mirrors_every_line_and_points_back_at_the_original()
    {
        var accountId = AccountId.New();
        var original = Entry(
            (PostingAccount.CustomerDeposit(accountId), PostingDirection.Debit, TestData.Usd(75m)),
            (PostingAccount.Cash(), PostingDirection.Credit, TestData.Usd(75m)));

        var reversal = original.CreateReversal(
            TransactionId.New(), "REV-20260730-000001", "duplicate charge", Now, Now);

        Assert.Equal(original.Id, reversal.ReversesJournalEntryId);
        Assert.Equal(original.TotalDebits, reversal.TotalCredits);
        Assert.Equal(PostingDirection.Credit, reversal.Lines[0].Direction);
        Assert.Equal(PostingDirection.Debit, reversal.Lines[1].Direction);

        // The two entries together have zero net effect - that is what "compensating" means.
        var combined = original.NetEffectOn(accountId) + reversal.NetEffectOn(accountId);
        Assert.True(combined.IsZero);
    }

    [Fact]
    public void The_original_entry_is_untouched_by_its_reversal()
    {
        var accountId = AccountId.New();
        var original = Entry(
            (PostingAccount.CustomerDeposit(accountId), PostingDirection.Debit, TestData.Usd(75m)),
            (PostingAccount.Cash(), PostingDirection.Credit, TestData.Usd(75m)));
        var lineIdsBefore = original.Lines.Select(l => l.Id).ToArray();

        _ = original.CreateReversal(TransactionId.New(), "REV-1", "reason", Now, Now);

        Assert.Equal(lineIdsBefore, original.Lines.Select(l => l.Id));
        Assert.Equal(PostingDirection.Debit, original.Lines[0].Direction);
        Assert.Null(original.ReversesJournalEntryId);
    }

    [Fact]
    public void Posting_date_and_effective_date_are_stored_separately()
    {
        var effective = Now.AddDays(-3);

        var entry = JournalEntry.Create(
            TransactionId.New(), "DEP-1", "backdated", Now, effective,
            [
                (PostingAccount.Cash(), PostingDirection.Debit, TestData.Usd(10m)),
                (PostingAccount.CustomerDeposit(AccountId.New()), PostingDirection.Credit, TestData.Usd(10m)),
            ]);

        Assert.Equal(Now, entry.PostingDateUtc);
        Assert.Equal(effective, entry.EffectiveDateUtc);
    }
}
