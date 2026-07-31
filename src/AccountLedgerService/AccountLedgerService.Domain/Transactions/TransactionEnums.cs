namespace AccountLedgerService.Domain.Transactions;

public enum TransactionType
{
    Deposit = 1,
    Withdrawal = 2,
    InternalTransfer = 3,
    HoldPlacement = 4,
    HoldRelease = 5,
    HoldCapture = 6,
    Reversal = 7,
}

/// <summary>
/// Lifecycle of a financial transaction. See <see cref="TransactionStateMachine"/> for the
/// allowed edges and the reasoning behind each one.
/// </summary>
public enum TransactionStatus
{
    /// <summary>Accepted and persisted, not yet touched the ledger.</summary>
    Pending = 1,

    /// <summary>A worker/handler has claimed it and is posting.</summary>
    Processing = 2,

    /// <summary>Ledger postings are committed. TERMINAL except for reversal.</summary>
    Completed = 3,

    /// <summary>Rejected by a business rule or an infrastructure failure. TERMINAL.</summary>
    Failed = 4,

    /// <summary>A completed transaction that has been compensated by a reversal entry. TERMINAL.</summary>
    Reversed = 5,

    /// <summary>Abandoned before any ledger effect. TERMINAL.</summary>
    Cancelled = 6,
}
