using AccountLedgerService.Domain.Exceptions;
using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Transactions;

/// <summary>
/// The request-level record of one money movement: what was asked for, what happened, and why.
/// </summary>
/// <remarks>
/// <para><b>Not the same thing as a journal entry.</b> The journal entry is the accounting fact;
/// this aggregate is the operational story around it - who asked, with which idempotency key,
/// what correlation id, which failure code. A failed withdrawal has a transaction row and NO
/// journal entry. Conflating the two means you either pollute the ledger with failures or lose
/// the record of them.</para>
///
/// <para>Every state change goes through the <see cref="TransactionStateMachine"/>, so the
/// aggregate cannot be dragged into an impossible state even by a buggy handler.</para>
/// </remarks>
public sealed class FinancialTransaction : AggregateRoot<TransactionId>
{
    private FinancialTransaction()
    {
        // EF Core materialisation.
        _currencyCode = string.Empty;
        IdempotencyKey = string.Empty;
        CorrelationId = string.Empty;
        Reference = string.Empty;
    }

    private FinancialTransaction(
        TransactionId id,
        TransactionType type,
        Money amount,
        AccountId? sourceAccountId,
        AccountId? destinationAccountId,
        string idempotencyKey,
        string correlationId,
        string reference,
        string? externalReference,
        DateTime nowUtc)
        : base(id)
    {
        if (!amount.IsPositive)
        {
            throw new NonPositiveAmountException(amount);
        }

        Type = type;
        Status = TransactionStatus.Pending;
        _amount = amount.Amount;
        _currencyCode = amount.Currency.Code;
        SourceAccountId = sourceAccountId;
        DestinationAccountId = destinationAccountId;
        IdempotencyKey = idempotencyKey;
        CorrelationId = correlationId;
        Reference = reference;
        ExternalReference = externalReference;
        CreatedAtUtc = nowUtc;
        UpdatedAtUtc = nowUtc;
    }

    private decimal _amount;
    private string _currencyCode;

    public TransactionType Type { get; private set; }

    public TransactionStatus Status { get; private set; }

    public Money Amount => Money.Create(_amount, Currency.FromCode(_currencyCode));

    /// <summary>Debited account. Null for a deposit (funds come from outside the bank).</summary>
    public AccountId? SourceAccountId { get; private set; }

    /// <summary>Credited account. Null for a withdrawal (funds leave the bank).</summary>
    public AccountId? DestinationAccountId { get; private set; }

    /// <summary>Client-supplied key that makes retries safe. Unique per (endpoint, key).</summary>
    public string IdempotencyKey { get; private set; }

    /// <summary>Flows from the inbound HTTP header through logs, outbox, Kafka and consumers.</summary>
    public string CorrelationId { get; private set; }

    /// <summary>Statement-facing reference, e.g. "WDR-20260730-7F3A".</summary>
    public string Reference { get; private set; }

    /// <summary>Reference from an outside system (card scheme, wire, ATM terminal).</summary>
    public string? ExternalReference { get; private set; }

    /// <summary>Set once the ledger postings are committed.</summary>
    public JournalEntryId? JournalEntryId { get; private set; }

    /// <summary>Populated on failure. Stable code plus a safe, non-leaking description.</summary>
    public string? FailureCode { get; private set; }

    public string? FailureDescription { get; private set; }

    public DateTime CreatedAtUtc { get; private set; }

    public DateTime UpdatedAtUtc { get; private set; }

    public DateTime? CompletedAtUtc { get; private set; }

    public HoldId? HoldId { get; private set; }

    /// <summary>For a reversal: the transaction being undone.</summary>
    public TransactionId? ReversesTransactionId { get; private set; }

    public static FinancialTransaction Start(
        TransactionType type,
        Money amount,
        AccountId? sourceAccountId,
        AccountId? destinationAccountId,
        string idempotencyKey,
        string correlationId,
        string reference,
        string? externalReference,
        DateTime nowUtc) =>
        new(TransactionId.New(), type, amount, sourceAccountId, destinationAccountId,
            idempotencyKey, correlationId, reference, externalReference, nowUtc);

    public void AttachHold(HoldId holdId) => HoldId = holdId;

    public void MarkReverses(TransactionId original) => ReversesTransactionId = original;

    public void MarkProcessing(DateTime nowUtc) => Transition(TransactionStatus.Processing, nowUtc);

    public void MarkCompleted(JournalEntryId journalEntryId, DateTime nowUtc)
    {
        Transition(TransactionStatus.Completed, nowUtc);
        JournalEntryId = journalEntryId;
        CompletedAtUtc = nowUtc;
    }

    /// <summary>
    /// Records a business or technical failure.
    /// </summary>
    /// <param name="failureCode">Stable machine code, e.g. "insufficient_funds".</param>
    /// <param name="description">
    /// Safe for the client to read. Never put a raw exception message, SQL text or stack trace
    /// here - it ends up in an API response and in Kafka.
    /// </param>
    public void MarkFailed(string failureCode, string description, DateTime nowUtc)
    {
        Transition(TransactionStatus.Failed, nowUtc);
        FailureCode = failureCode;
        FailureDescription = description;
    }

    public void MarkReversed(DateTime nowUtc) => Transition(TransactionStatus.Reversed, nowUtc);

    public void Cancel(string reason, DateTime nowUtc)
    {
        Transition(TransactionStatus.Cancelled, nowUtc);
        FailureCode = "cancelled";
        FailureDescription = reason;
    }

    private void Transition(TransactionStatus target, DateTime nowUtc)
    {
        TransactionStateMachine.EnsureCanTransition(Id, Status, target);
        Status = target;
        UpdatedAtUtc = nowUtc;
    }
}
