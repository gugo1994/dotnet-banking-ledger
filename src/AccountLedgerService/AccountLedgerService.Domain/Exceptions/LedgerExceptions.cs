using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Exceptions;

/// <summary>
/// Raised when a journal entry would not balance. This is a <b>programming</b> error surfacing as
/// a domain exception: the ledger must never accept it, so it fails loudly at construction time
/// rather than corrupting the books.
/// </summary>
public sealed class UnbalancedJournalEntryException : BusinessRuleViolationException
{
    public UnbalancedJournalEntryException(Money debits, Money credits)
        : base("unbalanced_journal_entry",
               $"Journal entry does not balance: debits {debits} != credits {credits}.")
    {
        WithDetail("totalDebits", debits.Amount);
        WithDetail("totalCredits", credits.Amount);
    }

    public UnbalancedJournalEntryException(string message)
        : base("unbalanced_journal_entry", message)
    {
    }
}

public sealed class HoldNotFoundException : NotFoundException
{
    public HoldNotFoundException(HoldId holdId)
        : base("hold_not_found", $"Hold {holdId} was not found.")
        => WithDetail("holdId", holdId.ToString());
}

public sealed class InvalidHoldStateException : ConflictException
{
    public InvalidHoldStateException(HoldId holdId, string status, string operation)
        : base("invalid_hold_state", $"Hold {holdId} is {status} and cannot be {operation}.")
    {
        WithDetail("holdId", holdId.ToString());
        WithDetail("holdStatus", status);
    }
}

public sealed class InvalidTransactionStateException : ConflictException
{
    public InvalidTransactionStateException(TransactionId transactionId, string from, string to)
        : base("invalid_transaction_state",
               $"Transaction {transactionId} cannot move from {from} to {to}.")
    {
        WithDetail("transactionId", transactionId.ToString());
        WithDetail("from", from);
        WithDetail("to", to);
    }
}

/// <summary>
/// The same Idempotency-Key was replayed with a <b>different</b> request body.
/// A replay with the same body returns the stored response instead (that is not an error).
/// </summary>
public sealed class DuplicateIdempotencyKeyException : ConflictException
{
    public DuplicateIdempotencyKeyException(string idempotencyKey)
        : base("idempotency_key_reuse",
               "This Idempotency-Key was already used for a different request payload.")
        => WithDetail("idempotencyKey", idempotencyKey);
}
