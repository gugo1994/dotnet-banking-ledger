using AccountLedgerService.Domain.Events;
using AccountLedgerService.Domain.Exceptions;
using AccountLedgerService.Domain.Holds;
using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Accounts;

/// <summary>
/// A customer bank account: the aggregate that owns every balance rule in this system.
/// </summary>
/// <remarks>
/// <para><b>Two balances, and they are not the same number.</b>
/// <list type="bullet">
/// <item><b>Ledger balance</b> - the sum of all posted journal lines. What the books say.</item>
/// <item><b>Available balance</b> - ledger balance minus active holds, plus any overdraft limit.
/// What the customer may actually spend right now.</item>
/// </list>
/// Withdrawals are checked against AVAILABLE. Statements are printed from LEDGER.</para>
///
/// <para><b>Materialised balance, and why it is safe.</b> The ledger is the source of truth, but
/// summing every line for a 20-year-old account on each withdrawal is not viable. So the balance
/// is cached in a column and updated <i>inside the same PostgreSQL transaction</i> as the journal
/// lines that caused the change. Either both land or neither does. A background reconciliation
/// job re-derives balances from the ledger and alarms on any drift
/// (see <c>ReconciliationService</c> and ADR-0010).</para>
///
/// <para><b>No public setters on financial state.</b> Balances change only through
/// <see cref="ApplyCredit"/> / <see cref="ApplyDebit"/>, which are <c>internal</c> so that only the
/// domain's own posting service may call them. The application layer physically cannot write a
/// balance without going through a balanced journal entry.</para>
/// </remarks>
public sealed class BankAccount : AggregateRoot<AccountId>
{
    private readonly List<Hold> _holds = [];

    private BankAccount()
    {
        // EF Core materialisation.
        _currencyCode = string.Empty;
        _accountNumber = string.Empty;
    }

    private BankAccount(
        AccountId id,
        CustomerId customerId,
        AccountNumber accountNumber,
        Currency currency,
        OverdraftPolicy overdraftPolicy,
        decimal lowBalanceThreshold,
        DateTime nowUtc)
        : base(id)
    {
        CustomerId = customerId;
        _accountNumber = accountNumber.Value;
        _currencyCode = currency.Code;
        _overdraftLimit = overdraftPolicy.Limit;
        _lowBalanceThreshold = lowBalanceThreshold;
        _ledgerBalance = 0m;
        _heldAmount = 0m;
        Status = AccountStatus.PendingActivation;
        OpenedAtUtc = nowUtc;
        UpdatedAtUtc = nowUtc;
    }

    // ---- persisted financial state: private fields, mapped by EF Core field access -----------
    // Not `readonly`: EF Core writes these directly when materialising a row. Nothing in the
    // domain mutates them - immutability here is enforced by there being no setter or method.
    private string _accountNumber;
    private string _currencyCode;
    private decimal _ledgerBalance;
    private decimal _heldAmount;
    private decimal _overdraftLimit;
    private decimal _lowBalanceThreshold;

    public CustomerId CustomerId { get; private set; }

    public AccountNumber AccountNumber => AccountNumber.Parse(_accountNumber);

    /// <summary>The only form of the account number that may be logged or published.</summary>
    public string AccountNumberMasked => Masking.MaskAccountNumber(_accountNumber);

    public Currency Currency => Currency.FromCode(_currencyCode);

    public AccountStatus Status { get; private set; }

    /// <summary>Sum of all posted ledger lines for this account.</summary>
    public Money LedgerBalance => Money.Create(_ledgerBalance, Currency);

    /// <summary>Total currently reserved by active holds.</summary>
    public Money HeldAmount => Money.Create(_heldAmount, Currency);

    /// <summary>Ledger balance minus holds. What the customer sees as "available".</summary>
    public Money AvailableBalance => Money.Create(_ledgerBalance - _heldAmount, Currency);

    /// <summary>Available balance plus any agreed overdraft: the true spending ceiling.</summary>
    public Money SpendableBalance => Money.Create(_ledgerBalance - _heldAmount + _overdraftLimit, Currency);

    public OverdraftPolicy OverdraftPolicy => OverdraftPolicy.Of(_overdraftLimit);

    public Money LowBalanceThreshold => Money.Create(_lowBalanceThreshold, Currency);

    public IReadOnlyList<Hold> Holds => _holds;

    public DateTime OpenedAtUtc { get; private set; }

    public DateTime UpdatedAtUtc { get; private set; }

    public DateTime? ActivatedAtUtc { get; private set; }

    public DateTime? BlockedAtUtc { get; private set; }

    public DateTime? ClosedAtUtc { get; private set; }

    /// <summary>
    /// Optimistic concurrency token, mapped to PostgreSQL's system column <c>xmin</c>.
    /// </summary>
    /// <remarks>
    /// <c>xmin</c> is the id of the transaction that last wrote the row, so PostgreSQL maintains it
    /// for free - no trigger, no manual increment, and no way for application code to forget to
    /// bump it. EF Core adds <c>WHERE xmin = @original</c> to every UPDATE; zero rows affected
    /// means somebody else won the race and EF throws <c>DbUpdateConcurrencyException</c>.
    /// See docs/09-concurrency.md for when this is enough and when you still need FOR UPDATE.
    /// </remarks>
    public uint Version { get; private set; }

    // ------------------------------------------------------------------------- lifecycle -----

    public static BankAccount Open(
        CustomerId customerId,
        AccountNumber accountNumber,
        Currency currency,
        OverdraftPolicy overdraftPolicy,
        decimal lowBalanceThreshold,
        DateTime nowUtc)
    {
        if (lowBalanceThreshold < 0m)
        {
            throw new InvalidMoneyException("Low balance threshold cannot be negative.");
        }

        var account = new BankAccount(
            AccountId.New(), customerId, accountNumber, currency,
            overdraftPolicy, lowBalanceThreshold, nowUtc);

        account.Raise(new AccountOpened(
            account.Id, customerId, account.AccountNumberMasked,
            currency.Code, account.Status.ToString(), nowUtc));

        return account;
    }

    public void Activate(string reason, DateTime nowUtc)
    {
        EnsureTransitionAllowed(AccountStatus.Active);
        ChangeStatus(AccountStatus.Active, reason, nowUtc);
        ActivatedAtUtc = nowUtc;
    }

    public void Block(string reason, DateTime nowUtc)
    {
        EnsureTransitionAllowed(AccountStatus.Blocked);
        ChangeStatus(AccountStatus.Blocked, reason, nowUtc);
        BlockedAtUtc = nowUtc;
    }

    public void Unblock(string reason, DateTime nowUtc)
    {
        if (Status != AccountStatus.Blocked)
        {
            throw new InvalidAccountStatusTransitionException(Id, Status.ToString(), nameof(AccountStatus.Active));
        }

        ChangeStatus(AccountStatus.Active, reason, nowUtc);
        BlockedAtUtc = null;
    }

    /// <summary>
    /// Closes the account. Refuses while any money or any active hold remains: closing a
    /// non-empty account either strands customer funds or silently writes them off.
    /// </summary>
    public void Close(string reason, DateTime nowUtc)
    {
        EnsureTransitionAllowed(AccountStatus.Closed);

        if (!LedgerBalance.IsZero)
        {
            throw new AccountNotEmptyException(Id, LedgerBalance);
        }

        if (_holds.Exists(h => h.IsActive))
        {
            throw new AccountNotEmptyException(Id, HeldAmount);
        }

        ChangeStatus(AccountStatus.Closed, reason, nowUtc);
        ClosedAtUtc = nowUtc;
    }

    private void ChangeStatus(AccountStatus target, string reason, DateTime nowUtc)
    {
        var previous = Status;
        Status = target;
        UpdatedAtUtc = nowUtc;
        Raise(new AccountStatusChanged(
            Id, CustomerId, previous.ToString(), target.ToString(), reason, nowUtc));
    }

    private void EnsureTransitionAllowed(AccountStatus target)
    {
        var allowed = Status switch
        {
            AccountStatus.PendingActivation => target is AccountStatus.Active or AccountStatus.Closed,
            AccountStatus.Active => target is AccountStatus.Blocked or AccountStatus.Closed,
            AccountStatus.Blocked => target is AccountStatus.Active or AccountStatus.Closed,
            AccountStatus.Closed => false,
            _ => false,
        };

        if (!allowed)
        {
            throw new InvalidAccountStatusTransitionException(Id, Status.ToString(), target.ToString());
        }
    }

    // ------------------------------------------------------------------------ guard rails ----

    /// <summary>Throws unless the account is Active. Called before every money movement.</summary>
    public void EnsureOperational(string operation)
    {
        if (Status != AccountStatus.Active)
        {
            throw new AccountBlockedException(Id, Status.ToString(), operation);
        }
    }

    /// <summary>Throws unless the amount is positive and in this account's currency.</summary>
    public void EnsureCompatible(Money amount)
    {
        if (amount.Currency != Currency)
        {
            throw new CurrencyMismatchException(Currency.Code, amount.Currency.Code);
        }

        if (!amount.IsPositive)
        {
            throw new NonPositiveAmountException(amount);
        }
    }

    /// <summary>
    /// Throws <see cref="InsufficientFundsException"/> unless <paramref name="amount"/> fits
    /// inside available balance + overdraft.
    /// </summary>
    public void EnsureSufficientFunds(Money amount)
    {
        if (amount > SpendableBalance)
        {
            throw new InsufficientFundsException(Id, amount, SpendableBalance);
        }
    }

    // -------------------------------------------------------------- balance mutation (internal)

    /// <summary>
    /// Increases the ledger balance. <c>internal</c>: only <c>TransactionPosting</c> may call it,
    /// and it always does so together with a balanced journal entry.
    /// </summary>
    internal void ApplyCredit(Money amount, DateTime nowUtc)
    {
        EnsureCompatible(amount);
        _ledgerBalance += amount.Amount;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>Decreases the ledger balance. See <see cref="ApplyCredit"/> for why it is internal.</summary>
    internal void ApplyDebit(Money amount, DateTime nowUtc)
    {
        EnsureCompatible(amount);
        _ledgerBalance -= amount.Amount;
        UpdatedAtUtc = nowUtc;
    }

    /// <summary>
    /// Emits <see cref="LowBalanceDetected"/> only when the balance crossed the threshold on
    /// THIS operation (edge-triggered), so the customer is warned once, not on every purchase.
    /// </summary>
    internal void DetectLowBalance(Money availableBefore, DateTime nowUtc)
    {
        if (_lowBalanceThreshold <= 0m)
        {
            return;
        }

        var threshold = _lowBalanceThreshold;
        var after = AvailableBalance.Amount;
        if (availableBefore.Amount >= threshold && after < threshold)
        {
            Raise(new LowBalanceDetected(
                Id, CustomerId, after, threshold, Currency.Code, nowUtc));
        }
    }

    internal void RaiseDomainEvent(IDomainEvent domainEvent) => Raise(domainEvent);

    // ------------------------------------------------------------------------------ holds ----

    /// <summary>
    /// Reserves funds. Reduces available balance immediately; ledger balance is untouched.
    /// </summary>
    internal Hold PlaceHold(
        Money amount,
        string reason,
        DateTime nowUtc,
        DateTime? expiresAtUtc,
        string? externalReference)
    {
        EnsureOperational("place_hold");
        EnsureCompatible(amount);
        EnsureSufficientFunds(amount);

        var availableBefore = AvailableBalance;
        var hold = new Hold(HoldId.New(), Id, amount, reason, nowUtc, expiresAtUtc, externalReference);
        _holds.Add(hold);
        _heldAmount += amount.Amount;
        UpdatedAtUtc = nowUtc;

        Raise(new HoldPlaced(
            Id, CustomerId, hold.Id, amount.Amount, Currency.Code,
            AvailableBalance.Amount, expiresAtUtc, reason, nowUtc));

        DetectLowBalance(availableBefore, nowUtc);
        return hold;
    }

    internal Hold ReleaseHold(HoldId holdId, string reason, DateTime nowUtc)
    {
        var hold = FindActiveHold(holdId);
        hold.Release(nowUtc);
        _heldAmount -= hold.Amount.Amount;
        UpdatedAtUtc = nowUtc;

        Raise(new HoldReleased(
            Id, CustomerId, hold.Id, hold.Amount.Amount, Currency.Code,
            AvailableBalance.Amount, reason, nowUtc));

        return hold;
    }

    /// <summary>
    /// Turns a hold into a real debit. The captured amount may be LOWER than the held amount
    /// (a restaurant authorises 120 and captures 104); the difference is released.
    /// </summary>
    internal Hold CaptureHold(HoldId holdId, Money captureAmount, TransactionId transactionId, DateTime nowUtc)
    {
        EnsureOperational("capture_hold");
        EnsureCompatible(captureAmount);

        var hold = FindActiveHold(holdId);
        if (captureAmount > hold.Amount)
        {
            throw new InsufficientFundsException(Id, captureAmount, hold.Amount);
        }

        var availableBefore = AvailableBalance;

        // Release the whole reservation first, then debit the captured part. Doing it in this
        // order keeps available balance monotonic and avoids a transient over-reservation.
        _heldAmount -= hold.Amount.Amount;
        hold.Capture(transactionId, nowUtc);
        ApplyDebit(captureAmount, nowUtc);

        Raise(new HoldCaptured(
            Id, CustomerId, hold.Id, transactionId, captureAmount.Amount, Currency.Code,
            LedgerBalance.Amount, AvailableBalance.Amount, nowUtc));

        DetectLowBalance(availableBefore, nowUtc);
        return hold;
    }

    /// <summary>Sweeps holds whose expiry has passed. Called by the hold-expiry background worker.</summary>
    internal IReadOnlyList<Hold> ExpireDueHolds(DateTime nowUtc)
    {
        var expired = new List<Hold>();
        foreach (var hold in _holds.Where(h => h.HasExpired(nowUtc)).ToList())
        {
            hold.Expire(nowUtc);
            _heldAmount -= hold.Amount.Amount;
            expired.Add(hold);

            Raise(new HoldReleased(
                Id, CustomerId, hold.Id, hold.Amount.Amount, Currency.Code,
                AvailableBalance.Amount, "expired", nowUtc));
        }

        if (expired.Count > 0)
        {
            UpdatedAtUtc = nowUtc;
        }

        return expired;
    }

    private Hold FindActiveHold(HoldId holdId)
    {
        var hold = _holds.Find(h => h.Id == holdId) ?? throw new HoldNotFoundException(holdId);
        if (!hold.IsActive)
        {
            throw new InvalidHoldStateException(holdId, hold.Status.ToString(), "modified");
        }

        return hold;
    }

    /// <summary>Test/reconciliation hook: recompute the held total from the hold collection.</summary>
    public Money RecomputeHeldAmountFromHolds() =>
        Money.Sum(_holds.Where(h => h.IsActive).Select(h => h.Amount), Currency);
}
