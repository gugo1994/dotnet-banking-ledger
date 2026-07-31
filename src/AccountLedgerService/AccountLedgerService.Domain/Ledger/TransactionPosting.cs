using AccountLedgerService.Domain.Accounts;
using AccountLedgerService.Domain.Events;
using AccountLedgerService.Domain.Exceptions;
using AccountLedgerService.Domain.Holds;
using AccountLedgerService.Domain.Transactions;
using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Ledger;

/// <summary>What a posting produced: the balanced entry, plus the hold when one was involved.</summary>
public sealed record PostingResult(JournalEntry JournalEntry, Hold? Hold = null);

/// <summary>
/// The single sanctioned way to move money. A DOMAIN SERVICE.
/// </summary>
/// <remarks>
/// <para><b>Why a domain service and not a method on the aggregate.</b> A transfer touches TWO
/// <see cref="BankAccount"/> aggregates plus a <see cref="JournalEntry"/>. No single aggregate
/// owns that rule, and putting <c>source.TransferTo(destination, ...)</c> on one of them would
/// make the source aggregate mutate the other - exactly the coupling aggregates exist to prevent.
/// Behaviour that spans aggregates belongs in a stateless domain service.</para>
///
/// <para><b>Why every method here is the only door.</b> <see cref="BankAccount.ApplyCredit"/> and
/// <see cref="BankAccount.ApplyDebit"/> are <c>internal</c> to this assembly, so the application
/// layer cannot change a balance at all. It must come through one of these methods, and every one
/// of them builds a balanced <see cref="JournalEntry"/> in the same breath. That is how "the
/// materialised balance can never disagree with the ledger" is enforced by the compiler rather
/// than by a code review.</para>
///
/// <para><b>Static and stateless</b> on purpose: no dependencies, no clock, no repository - the
/// caller passes <c>nowUtc</c> in. Which makes every rule in here testable with three lines and
/// zero mocks.</para>
/// </remarks>
public static class TransactionPosting
{
    /// <summary>
    /// Cash in. DEBIT bank cash (asset up), CREDIT the customer's deposit account (liability up).
    /// </summary>
    /// <remarks>
    /// A deposit is allowed to be the operation that un-does an overdraft, so there is no
    /// sufficient-funds check - only currency, positivity and account status.
    /// </remarks>
    public static PostingResult Deposit(
        BankAccount account,
        FinancialTransaction transaction,
        Money amount,
        DateTime nowUtc,
        DateTime? effectiveDateUtc = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(transaction);

        account.EnsureOperational("deposit");
        account.EnsureCompatible(amount);

        var entry = JournalEntry.Create(
            transaction.Id,
            transaction.Reference,
            $"Deposit to {account.AccountNumberMasked}",
            nowUtc,
            effectiveDateUtc ?? nowUtc,
            [
                (PostingAccount.Cash(), PostingDirection.Debit, amount),
                (PostingAccount.CustomerDeposit(account.Id), PostingDirection.Credit, amount),
            ]);

        account.ApplyCredit(amount, nowUtc);

        account.RaiseDomainEvent(new MoneyDeposited(
            account.Id, account.CustomerId, transaction.Id,
            amount.Amount, amount.Currency.Code,
            account.LedgerBalance.Amount, account.AvailableBalance.Amount, nowUtc));

        return new PostingResult(entry);
    }

    /// <summary>
    /// Cash out. DEBIT the customer's deposit account (liability down), CREDIT bank cash.
    /// </summary>
    public static PostingResult Withdraw(
        BankAccount account,
        FinancialTransaction transaction,
        Money amount,
        DateTime nowUtc,
        DateTime? effectiveDateUtc = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(transaction);

        account.EnsureOperational("withdrawal");
        account.EnsureCompatible(amount);
        account.EnsureSufficientFunds(amount);

        var availableBefore = account.AvailableBalance;

        var entry = JournalEntry.Create(
            transaction.Id,
            transaction.Reference,
            $"Withdrawal from {account.AccountNumberMasked}",
            nowUtc,
            effectiveDateUtc ?? nowUtc,
            [
                (PostingAccount.CustomerDeposit(account.Id), PostingDirection.Debit, amount),
                (PostingAccount.Cash(), PostingDirection.Credit, amount),
            ]);

        account.ApplyDebit(amount, nowUtc);

        account.RaiseDomainEvent(new MoneyWithdrawn(
            account.Id, account.CustomerId, transaction.Id,
            amount.Amount, amount.Currency.Code,
            account.LedgerBalance.Amount, account.AvailableBalance.Amount, nowUtc));

        account.DetectLowBalance(availableBefore, nowUtc);
        return new PostingResult(entry);
    }

    /// <summary>
    /// Money between two accounts of this bank. DEBIT source deposit, CREDIT destination deposit.
    /// </summary>
    /// <remarks>
    /// <para><b>Money is conserved by construction.</b> Both legs are lines of ONE journal entry,
    /// so the balanced-entry invariant makes "debit 100, credit 90" impossible to express. There
    /// is no window in which the money exists in neither account or in both - the entry and both
    /// balance updates commit in a single PostgreSQL transaction (ADR-0003).</para>
    /// <para>Cash is untouched: an internal transfer does not change how much money the bank
    /// holds, only who it owes it to.</para>
    /// </remarks>
    public static PostingResult Transfer(
        BankAccount source,
        BankAccount destination,
        FinancialTransaction transaction,
        Money amount,
        DateTime nowUtc,
        DateTime? effectiveDateUtc = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(transaction);

        if (source.Id == destination.Id)
        {
            throw new SameAccountTransferException(source.Id);
        }

        source.EnsureOperational("transfer_out");
        destination.EnsureOperational("transfer_in");

        // Both accounts must be in the transfer currency. Cross-currency transfer needs an FX
        // leg and a rate, which this system deliberately does not model.
        source.EnsureCompatible(amount);
        destination.EnsureCompatible(amount);
        source.EnsureSufficientFunds(amount);

        var availableBefore = source.AvailableBalance;

        var entry = JournalEntry.Create(
            transaction.Id,
            transaction.Reference,
            $"Transfer {source.AccountNumberMasked} -> {destination.AccountNumberMasked}",
            nowUtc,
            effectiveDateUtc ?? nowUtc,
            [
                (PostingAccount.CustomerDeposit(source.Id), PostingDirection.Debit, amount),
                (PostingAccount.CustomerDeposit(destination.Id), PostingDirection.Credit, amount),
            ]);

        source.ApplyDebit(amount, nowUtc);
        destination.ApplyCredit(amount, nowUtc);

        source.RaiseDomainEvent(new TransferCompleted(
            transaction.Id, source.Id, destination.Id,
            source.CustomerId, destination.CustomerId,
            amount.Amount, amount.Currency.Code,
            source.LedgerBalance.Amount, destination.LedgerBalance.Amount, nowUtc));

        source.DetectLowBalance(availableBefore, nowUtc);
        return new PostingResult(entry);
    }

    /// <summary>
    /// Places a hold. Produces NO journal entry - nothing has moved yet, only the available
    /// balance is constrained. Returns the hold so the caller can persist and report it.
    /// </summary>
    public static Hold PlaceHold(
        BankAccount account,
        Money amount,
        string reason,
        DateTime nowUtc,
        DateTime? expiresAtUtc,
        string? externalReference) =>
        account is null
            ? throw new ArgumentNullException(nameof(account))
            : account.PlaceHold(amount, reason, nowUtc, expiresAtUtc, externalReference);

    /// <summary>Releases a hold. Also produces no journal entry.</summary>
    public static Hold ReleaseHold(BankAccount account, HoldId holdId, string reason, DateTime nowUtc) =>
        account is null
            ? throw new ArgumentNullException(nameof(account))
            : account.ReleaseHold(holdId, reason, nowUtc);

    /// <summary>
    /// Settles a hold: THIS is where the money actually moves, so this is where the entry appears.
    /// DEBIT the customer's deposit account, CREDIT cash.
    /// </summary>
    public static PostingResult CaptureHold(
        BankAccount account,
        FinancialTransaction transaction,
        HoldId holdId,
        Money captureAmount,
        DateTime nowUtc,
        DateTime? effectiveDateUtc = null)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(transaction);

        var entry = JournalEntry.Create(
            transaction.Id,
            transaction.Reference,
            $"Hold capture on {account.AccountNumberMasked}",
            nowUtc,
            effectiveDateUtc ?? nowUtc,
            [
                (PostingAccount.CustomerDeposit(account.Id), PostingDirection.Debit, captureAmount),
                (PostingAccount.Cash(), PostingDirection.Credit, captureAmount),
            ]);

        // CaptureHold performs its own status/currency/amount validation and the debit.
        var hold = account.CaptureHold(holdId, captureAmount, transaction.Id, nowUtc);

        return new PostingResult(entry, hold);
    }

    /// <summary>
    /// Compensates an already-posted entry by writing its mirror image.
    /// </summary>
    /// <remarks>
    /// <para>The original rows are never touched. <paramref name="affectedAccounts"/> must contain
    /// every customer account referenced by the original entry, because their materialised
    /// balances have to move with the reversing lines.</para>
    /// <para>Status is deliberately NOT checked here: a reversal must succeed even against a
    /// blocked account, since blocking is often the reason the reversal is happening.</para>
    /// </remarks>
    public static PostingResult Reverse(
        JournalEntry original,
        FinancialTransaction reversalTransaction,
        IReadOnlyDictionary<AccountId, BankAccount> affectedAccounts,
        string reason,
        DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(reversalTransaction);
        ArgumentNullException.ThrowIfNull(affectedAccounts);

        var reversal = original.CreateReversal(
            reversalTransaction.Id, reversalTransaction.Reference, reason, nowUtc, nowUtc);

        foreach (var line in reversal.Lines.Where(l => l.PostingAccountKind == PostingAccountKind.CustomerDeposit))
        {
            var accountId = new AccountId(line.PostingAccountReference);
            if (!affectedAccounts.TryGetValue(accountId, out var account))
            {
                throw new AccountNotFoundException(accountId);
            }

            if (line.Direction == PostingDirection.Credit)
            {
                account.ApplyCredit(line.Amount, nowUtc);
            }
            else
            {
                account.ApplyDebit(line.Amount, nowUtc);
            }
        }

        return new PostingResult(reversal);
    }
}
