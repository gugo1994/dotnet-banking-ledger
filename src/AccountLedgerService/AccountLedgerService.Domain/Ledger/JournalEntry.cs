using AccountLedgerService.Domain.Exceptions;
using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Ledger;

/// <summary>
/// A balanced set of <see cref="LedgerLine"/>s posted atomically. The unit of financial truth.
/// </summary>
/// <remarks>
/// <para><b>The invariant.</b> Total debits == total credits, in a single currency, with at least
/// two lines and every amount strictly positive. It is checked in the factory, so an unbalanced
/// entry cannot be constructed - not "is validated later", not "is checked by a service":
/// there is no code path that produces one.</para>
///
/// <para><b>Two dates, on purpose.</b> <see cref="PostingDateUtc"/> is when the bank booked the
/// entry (system time). <see cref="EffectiveDateUtc"/> is the value date the money is treated as
/// having moved. They differ for backdated corrections, weekend settlement and cut-off times, and
/// interest is calculated on the effective date. Collapsing them into one column is a mistake you
/// discover during your first month-end close.</para>
///
/// <para><b>Aggregate root.</b> Lines are only reachable through their entry, which is what makes
/// "balanced" enforceable: nothing outside can add a line on its own.</para>
/// </remarks>
public sealed class JournalEntry : AggregateRoot<JournalEntryId>
{
    private readonly List<LedgerLine> _lines = [];

    private JournalEntry()
    {
        // EF Core materialisation.
        _currencyCode = string.Empty;
        TransactionReference = string.Empty;
        Description = string.Empty;
    }

    private JournalEntry(
        JournalEntryId id,
        TransactionId transactionId,
        string transactionReference,
        string description,
        Currency currency,
        DateTime postingDateUtc,
        DateTime effectiveDateUtc,
        JournalEntryId? reversesEntryId)
        : base(id)
    {
        TransactionId = transactionId;
        TransactionReference = transactionReference;
        Description = description;
        _currencyCode = currency.Code;
        PostingDateUtc = postingDateUtc;
        EffectiveDateUtc = effectiveDateUtc;
        ReversesJournalEntryId = reversesEntryId;
    }

    private string _currencyCode;

    /// <summary>The financial transaction this entry books. One transaction -> one entry.</summary>
    public TransactionId TransactionId { get; private set; }

    /// <summary>Human/interbank-facing reference printed on statements, e.g. "TRF-20260730-0001".</summary>
    public string TransactionReference { get; private set; }

    public string Description { get; private set; }

    public Currency Currency => Currency.FromCode(_currencyCode);

    /// <summary>When the bank booked it (system time, UTC).</summary>
    public DateTime PostingDateUtc { get; private set; }

    /// <summary>Value date: when the money is treated as having moved (UTC).</summary>
    public DateTime EffectiveDateUtc { get; private set; }

    /// <summary>Set when this entry exists purely to undo another one.</summary>
    public JournalEntryId? ReversesJournalEntryId { get; private set; }

    public IReadOnlyList<LedgerLine> Lines => _lines;

    public Money TotalDebits => SumOf(PostingDirection.Debit);

    public Money TotalCredits => SumOf(PostingDirection.Credit);

    private Money SumOf(PostingDirection direction) =>
        Money.Sum(_lines.Where(l => l.Direction == direction).Select(l => l.Amount), Currency);

    /// <summary>
    /// Builds a balanced entry from a set of postings, or throws.
    /// </summary>
    /// <param name="postings">
    /// (account, direction, amount) triples. Order defines <see cref="LedgerLine.Sequence"/>.
    /// </param>
    public static JournalEntry Create(
        TransactionId transactionId,
        string transactionReference,
        string description,
        DateTime postingDateUtc,
        DateTime effectiveDateUtc,
        IReadOnlyList<(PostingAccount Account, PostingDirection Direction, Money Amount)> postings,
        JournalEntryId? reversesEntryId = null)
    {
        ArgumentNullException.ThrowIfNull(postings);
        if (postings.Count < 2)
        {
            throw new UnbalancedJournalEntryException(
                $"A journal entry needs at least two lines, got {postings.Count}.");
        }

        var currency = postings[0].Amount.Currency;
        // Single-currency invariant. Cross-currency entries need an FX pair and a rate; that is a
        // deliberate non-goal here (see docs/05-double-entry-ledger.md).
        foreach (var posting in postings)
        {
            if (posting.Amount.Currency != currency)
            {
                throw new CurrencyMismatchException(currency.Code, posting.Amount.Currency.Code);
            }
        }

        var entry = new JournalEntry(
            JournalEntryId.New(),
            transactionId,
            transactionReference,
            description,
            currency,
            postingDateUtc,
            effectiveDateUtc,
            reversesEntryId);

        var sequence = 0;
        foreach (var posting in postings)
        {
            entry._lines.Add(new LedgerLine(
                Guid.CreateVersion7(),
                entry.Id,
                sequence++,
                posting.Account,
                posting.Direction,
                posting.Amount));
        }

        entry.EnsureBalanced();
        return entry;
    }

    /// <summary>
    /// Produces the compensating entry that undoes this one: same lines, opposite directions.
    /// </summary>
    /// <remarks>
    /// This is the ONLY sanctioned way to correct the ledger. Deleting or editing the original
    /// destroys the audit trail and makes historical statements irreproducible; regulators
    /// require that a statement printed today for last month matches the one printed last month.
    /// </remarks>
    public JournalEntry CreateReversal(
        TransactionId reversalTransactionId,
        string reversalReference,
        string reason,
        DateTime postingDateUtc,
        DateTime effectiveDateUtc)
    {
        var flipped = _lines
            .OrderBy(l => l.Sequence)
            .Select(l => (
                l.PostingAccount,
                Direction: l.Direction == PostingDirection.Debit ? PostingDirection.Credit : PostingDirection.Debit,
                l.Amount))
            .ToList();

        return Create(
            reversalTransactionId,
            reversalReference,
            $"REVERSAL of {TransactionReference}: {reason}",
            postingDateUtc,
            effectiveDateUtc,
            flipped,
            reversesEntryId: Id);
    }

    /// <summary>Net effect of this entry on one customer account's balance.</summary>
    public Money NetEffectOn(AccountId accountId)
    {
        var reference = accountId.Value;
        var relevant = _lines.Where(l =>
            l.PostingAccountKind == PostingAccountKind.CustomerDeposit &&
            l.PostingAccountReference == reference);

        return Money.Sum(relevant.Select(l => l.SignedForLiability), Currency);
    }

    private void EnsureBalanced()
    {
        var debits = TotalDebits;
        var credits = TotalCredits;
        if (debits != credits)
        {
            throw new UnbalancedJournalEntryException(debits, credits);
        }

        if (debits.IsZero)
        {
            throw new UnbalancedJournalEntryException("A journal entry cannot post a zero total.");
        }
    }
}
