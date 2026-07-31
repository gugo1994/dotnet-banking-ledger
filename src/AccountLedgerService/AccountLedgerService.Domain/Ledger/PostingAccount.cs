using System.Globalization;
using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Ledger;

/// <summary>Chart-of-accounts classification for a ledger line.</summary>
public enum PostingAccountKind
{
    /// <summary>LIABILITY. One per customer bank account: what the bank owes that customer.</summary>
    CustomerDeposit = 1,

    /// <summary>ASSET. Physical/settlement cash. The contra account for deposits and withdrawals.</summary>
    Cash = 2,

    /// <summary>LIABILITY. Funds reserved by an active hold, moved out of the spendable pool.</summary>
    HoldReserve = 3,

    /// <summary>ASSET/LIABILITY suspense. Used when one leg of an operation cannot be resolved yet.</summary>
    Suspense = 4,

    /// <summary>INCOME. Fees charged by the bank.</summary>
    FeeIncome = 5,
}

/// <summary>
/// Identifies which chart-of-accounts bucket a <see cref="LedgerLine"/> posts to.
/// </summary>
/// <remarks>
/// <c>readonly record struct</c>: an enum plus an optional GUID, immutable, compared by value.
/// <see cref="Reference"/> is the customer account id for <see cref="PostingAccountKind.CustomerDeposit"/>
/// and <see cref="PostingAccountKind.HoldReserve"/>; <see cref="Guid.Empty"/> for the bank-level
/// accounts, which are per-currency singletons.
/// </remarks>
public readonly record struct PostingAccount(PostingAccountKind Kind, Guid Reference)
{
    public static PostingAccount CustomerDeposit(AccountId accountId) =>
        new(PostingAccountKind.CustomerDeposit, accountId.Value);

    public static PostingAccount HoldReserve(AccountId accountId) =>
        new(PostingAccountKind.HoldReserve, accountId.Value);

    public static PostingAccount Cash() => new(PostingAccountKind.Cash, Guid.Empty);

    public static PostingAccount Suspense() => new(PostingAccountKind.Suspense, Guid.Empty);

    public static PostingAccount FeeIncome() => new(PostingAccountKind.FeeIncome, Guid.Empty);

    /// <summary>True when this line belongs to a specific customer account.</summary>
    public bool IsCustomerScoped =>
        Kind is PostingAccountKind.CustomerDeposit or PostingAccountKind.HoldReserve;

    public AccountId? AsAccountId() => IsCustomerScoped ? new AccountId(Reference) : null;

    /// <summary>Human-readable chart-of-accounts code, e.g. "LIAB:DEPOSIT:0a1b...".</summary>
    public string Code => Kind switch
    {
        PostingAccountKind.CustomerDeposit => string.Create(CultureInfo.InvariantCulture, $"LIAB:DEPOSIT:{Reference:N}"),
        PostingAccountKind.HoldReserve => string.Create(CultureInfo.InvariantCulture, $"LIAB:HOLD:{Reference:N}"),
        PostingAccountKind.Cash => "ASSET:CASH",
        PostingAccountKind.Suspense => "ASSET:SUSPENSE",
        PostingAccountKind.FeeIncome => "INCOME:FEES",
        _ => "UNKNOWN",
    };

    public override string ToString() => Code;
}
