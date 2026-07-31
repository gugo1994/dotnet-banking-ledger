using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Ledger;

/// <summary>
/// One side of a posting: an amount, a direction, and the chart-of-accounts bucket it hits.
/// </summary>
/// <remarks>
/// <para>A <b>class</b>, not a record: EF Core persists it as an entity with its own primary key,
/// and it is a child of <see cref="JournalEntry"/> rather than a free-floating value.</para>
///
/// <para><b>Immutability is the point.</b> Every setter is private and there is no mutating
/// method. Once a line is written it is history. Corrections are made by posting a new,
/// compensating entry (see <see cref="JournalEntry.CreateReversal"/>), never by editing this row.
/// The database enforces the same rule with a trigger (see the ledger migration).</para>
///
/// <para><see cref="Amount"/> is always POSITIVE; the sign lives in <see cref="Direction"/>.
/// Storing signed amounts is the classic mistake: it makes "sum of debits" queries ambiguous and
/// hides sign-flip bugs.</para>
/// </remarks>
public sealed class LedgerLine
{
    private LedgerLine()
    {
        // EF Core materialisation.
        _currencyCode = string.Empty;
    }

    internal LedgerLine(
        Guid id,
        JournalEntryId journalEntryId,
        int sequence,
        PostingAccount postingAccount,
        PostingDirection direction,
        Money amount)
    {
        if (!amount.IsPositive)
        {
            throw new NonPositiveLedgerAmountException(amount);
        }

        Id = id;
        JournalEntryId = journalEntryId;
        Sequence = sequence;
        PostingAccountKind = postingAccount.Kind;
        PostingAccountReference = postingAccount.Reference;
        Direction = direction;
        _amount = amount.Amount;
        _currencyCode = amount.Currency.Code;
    }

    // Money is stored as two columns (numeric + char(3)) via these private fields, then
    // recomposed by the Amount property. Keeping the raw fields private means no caller can
    // ever do `line.AmountValue += 5` or compare an amount without its currency.
    private decimal _amount;
    private string _currencyCode;

    public Guid Id { get; private set; }

    public JournalEntryId JournalEntryId { get; private set; }

    /// <summary>Position within the entry. Makes the ordering of lines deterministic.</summary>
    public int Sequence { get; private set; }

    public PostingAccountKind PostingAccountKind { get; private set; }

    public Guid PostingAccountReference { get; private set; }

    public PostingAccount PostingAccount => new(PostingAccountKind, PostingAccountReference);

    public PostingDirection Direction { get; private set; }

    public Money Amount => Money.Create(_amount, Currency.FromCode(_currencyCode));

    /// <summary>Signed contribution to this posting account's balance: +credit, -debit.</summary>
    /// <remarks>
    /// Liability accounts (a customer's deposit account) increase on the credit side, so for a
    /// customer account this value is exactly the change in their balance.
    /// </remarks>
    public Money SignedForLiability =>
        Direction == PostingDirection.Credit ? Amount : Amount.Negate();

    public override string ToString() =>
        $"{Direction,-6} {Amount,15} {PostingAccount.Code}";
}

public sealed class NonPositiveLedgerAmountException(Money amount)
    : InputValidationException("non_positive_ledger_amount",
        $"A ledger line amount must be strictly positive, got {amount}. " +
        "The sign of a posting is carried by its direction, not its amount.");
