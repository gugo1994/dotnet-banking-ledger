using Banking.SharedKernel;

namespace AccountLedgerService.Application.Contracts;

/// <summary>
/// The API surface types.
/// </summary>
/// <remarks>
/// <para><b>Records, and why they are not the EF entities.</b> Returning <c>BankAccount</c> from a
/// controller would (a) serialise internal fields and lazy-loaded collections, (b) make every
/// domain refactor a breaking API change, and (c) leak the full account number. These records are
/// the published contract; the mapping between them and the domain is deliberate and explicit.</para>
/// <para>Immutable + value equality + concise syntax is exactly what <c>record</c> exists for.</para>
/// </remarks>
public sealed record AccountResponse(
    Guid AccountId,
    Guid CustomerId,
    string AccountNumberMasked,
    string Currency,
    string Status,
    decimal LedgerBalance,
    decimal AvailableBalance,
    decimal HeldAmount,
    decimal OverdraftLimit,
    decimal LowBalanceThreshold,
    DateTime OpenedAtUtc,
    DateTime? ActivatedAtUtc,
    DateTime? BlockedAtUtc,
    DateTime? ClosedAtUtc);

/// <summary>Balance snapshot. Ledger and available are different numbers - see docs/03.</summary>
public sealed record BalanceResponse(
    Guid AccountId,
    string Currency,
    decimal LedgerBalance,
    decimal AvailableBalance,
    decimal HeldAmount,
    decimal OverdraftLimit,
    decimal SpendableBalance,
    DateTime AsOfUtc);

public sealed record TransactionResponse(
    Guid TransactionId,
    string Type,
    string Status,
    decimal Amount,
    string Currency,
    Guid? SourceAccountId,
    Guid? DestinationAccountId,
    string Reference,
    string? ExternalReference,
    Guid? JournalEntryId,
    string? FailureCode,
    string? FailureDescription,
    string CorrelationId,
    DateTime CreatedAtUtc,
    DateTime? CompletedAtUtc);

public sealed record HoldResponse(
    Guid HoldId,
    Guid AccountId,
    decimal Amount,
    string Currency,
    string Status,
    string Reason,
    string? ExternalReference,
    DateTime PlacedAtUtc,
    DateTime? ExpiresAtUtc,
    DateTime? ResolvedAtUtc,
    decimal AvailableBalanceAfter);

/// <summary>One line of a statement, derived from the immutable ledger.</summary>
public sealed record LedgerLineResponse(
    Guid LineId,
    Guid JournalEntryId,
    string PostingAccount,
    string Direction,
    decimal Amount,
    string Currency,
    string Description,
    string TransactionReference,
    DateTime PostingDateUtc,
    DateTime EffectiveDateUtc);

/// <summary>Result of comparing the materialised balance against the ledger.</summary>
public sealed record ReconciliationResult(
    Guid AccountId,
    decimal MaterialisedBalance,
    decimal LedgerDerivedBalance,
    decimal Difference,
    bool IsConsistent,
    decimal MaterialisedHeldAmount,
    decimal HoldDerivedAmount,
    bool HoldsConsistent,
    DateTime CheckedAtUtc);

public sealed record ReconciliationReport(
    int AccountsChecked,
    int Mismatches,
    IReadOnlyList<ReconciliationResult> Details,
    DateTime CheckedAtUtc);

public static class ResponseMapper
{
    public static AccountResponse ToResponse(this Domain.Accounts.BankAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new AccountResponse(
            account.Id.Value,
            account.CustomerId.Value,
            account.AccountNumberMasked,
            account.Currency.Code,
            account.Status.ToString(),
            account.LedgerBalance.Amount,
            account.AvailableBalance.Amount,
            account.HeldAmount.Amount,
            account.OverdraftPolicy.Limit,
            account.LowBalanceThreshold.Amount,
            account.OpenedAtUtc,
            account.ActivatedAtUtc,
            account.BlockedAtUtc,
            account.ClosedAtUtc);
    }

    public static BalanceResponse ToBalance(this Domain.Accounts.BankAccount account, DateTime asOfUtc)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new BalanceResponse(
            account.Id.Value,
            account.Currency.Code,
            account.LedgerBalance.Amount,
            account.AvailableBalance.Amount,
            account.HeldAmount.Amount,
            account.OverdraftPolicy.Limit,
            account.SpendableBalance.Amount,
            asOfUtc);
    }

    public static TransactionResponse ToResponse(this Domain.Transactions.FinancialTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        return new TransactionResponse(
            transaction.Id.Value,
            transaction.Type.ToString(),
            transaction.Status.ToString(),
            transaction.Amount.Amount,
            transaction.Amount.Currency.Code,
            transaction.SourceAccountId?.Value,
            transaction.DestinationAccountId?.Value,
            transaction.Reference,
            transaction.ExternalReference,
            transaction.JournalEntryId?.Value,
            transaction.FailureCode,
            transaction.FailureDescription,
            transaction.CorrelationId,
            transaction.CreatedAtUtc,
            transaction.CompletedAtUtc);
    }

    public static HoldResponse ToResponse(this Domain.Holds.Hold hold, decimal availableAfter)
    {
        ArgumentNullException.ThrowIfNull(hold);
        return new HoldResponse(
            hold.Id.Value,
            hold.AccountId.Value,
            hold.Amount.Amount,
            hold.Amount.Currency.Code,
            hold.Status.ToString(),
            hold.Reason,
            hold.ExternalReference,
            hold.PlacedAtUtc,
            hold.ExpiresAtUtc,
            hold.ResolvedAtUtc,
            availableAfter);
    }
}
