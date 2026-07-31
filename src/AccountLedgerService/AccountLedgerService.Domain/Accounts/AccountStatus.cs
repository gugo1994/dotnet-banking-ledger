namespace AccountLedgerService.Domain.Accounts;

/// <summary>
/// Lifecycle of a bank account.
/// </summary>
/// <remarks>
/// Allowed transitions (enforced by <see cref="BankAccount"/>):
/// <code>
///   PendingActivation --activate--> Active
///   PendingActivation --close-----> Closed
///   Active            --block-----> Blocked
///   Active            --close-----> Closed      (only when balance is zero)
///   Blocked           --unblock---> Active
///   Blocked           --close-----> Closed      (only when balance is zero)
///   Closed            --(terminal)
/// </code>
/// Permitted money movement per status:
/// <code>
///   PendingActivation : nothing
///   Active            : deposit, withdraw, transfer in/out, holds
///   Blocked           : nothing (deposits are refused too - a blocked account is usually
///                       blocked for legal/AML reasons, and accepting funds you cannot
///                       return is worse than rejecting them)
///   Closed            : nothing
/// </code>
/// </remarks>
public enum AccountStatus
{
    PendingActivation = 0,
    Active = 1,
    Blocked = 2,
    Closed = 3,
}
