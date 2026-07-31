namespace AccountLedgerService.Domain.Ledger;

/// <summary>
/// The two sides of every double-entry posting.
/// </summary>
/// <remarks>
/// Read these from the BANK's point of view, not the customer's - this is the single biggest
/// source of confusion for developers new to ledgers:
/// <code>
///   Debit  increases  ASSET      accounts (cash in the vault)
///          decreases  LIABILITY  accounts (what the bank owes customers)
///   Credit decreases  ASSET
///          increases  LIABILITY
/// </code>
/// A customer's current account is a LIABILITY of the bank: the bank owes that money back.
/// So a customer deposit CREDITS the customer's deposit account and DEBITS cash.
/// That is why your bank statement says "credit" when money arrives - the statement is printed
/// from the bank's ledger, not yours.
/// </remarks>
public enum PostingDirection
{
    Debit = 1,
    Credit = 2,
}
