using AccountLedgerService.Domain.Exceptions;
using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Holds;

public enum HoldStatus
{
    /// <summary>Reserving funds right now: counted against available balance.</summary>
    Active = 1,

    /// <summary>Reservation cancelled, funds spendable again. No ledger effect.</summary>
    Released = 2,

    /// <summary>Reservation turned into a real debit. Ledger effect at capture time.</summary>
    Captured = 3,

    /// <summary>Passed its expiry without capture; treated as released.</summary>
    Expired = 4,
}

/// <summary>
/// A reservation of funds: the classic card-authorisation model.
/// </summary>
/// <remarks>
/// <para><b>Why holds exist.</b> When you pay at a restaurant the amount is *authorised* instantly
/// but *settled* hours or days later. Between those moments the money must not be spendable, yet
/// it has not actually left the account. A hold reduces the AVAILABLE balance while leaving the
/// LEDGER balance untouched - which is exactly why a bank shows you two numbers.</para>
///
/// <para><b>No ledger posting on placement.</b> Placing a hold moves nothing; it only constrains
/// what may be spent. Capture is the moment the money moves, and that is the moment a journal
/// entry is written. Posting at placement time would inflate turnover figures and double-count
/// on capture.</para>
///
/// <para>A class, not a record: it is an entity with identity and a lifecycle.</para>
/// </remarks>
public sealed class Hold : Entity<HoldId>
{
    private Hold()
    {
        // EF Core materialisation.
        _currencyCode = string.Empty;
        Reason = string.Empty;
    }

    internal Hold(
        HoldId id,
        AccountId accountId,
        Money amount,
        string reason,
        DateTime placedAtUtc,
        DateTime? expiresAtUtc,
        string? externalReference)
        : base(id)
    {
        AccountId = accountId;
        _amount = amount.Amount;
        _currencyCode = amount.Currency.Code;
        Reason = reason;
        Status = HoldStatus.Active;
        PlacedAtUtc = placedAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        ExternalReference = externalReference;
    }

    private decimal _amount;
    private string _currencyCode;

    public AccountId AccountId { get; private set; }

    public Money Amount => Money.Create(_amount, Currency.FromCode(_currencyCode));

    public HoldStatus Status { get; private set; }

    public string Reason { get; private set; }

    public string? ExternalReference { get; private set; }

    public DateTime PlacedAtUtc { get; private set; }

    public DateTime? ExpiresAtUtc { get; private set; }

    public DateTime? ResolvedAtUtc { get; private set; }

    /// <summary>Set when the hold was captured, linking it to the debit that settled it.</summary>
    public TransactionId? CaptureTransactionId { get; private set; }

    public bool IsActive => Status == HoldStatus.Active;

    public bool HasExpired(DateTime nowUtc) =>
        Status == HoldStatus.Active && ExpiresAtUtc is { } expiry && expiry <= nowUtc;

    internal void Release(DateTime nowUtc)
    {
        EnsureActive("released");
        Status = HoldStatus.Released;
        ResolvedAtUtc = nowUtc;
    }

    internal void Expire(DateTime nowUtc)
    {
        EnsureActive("expired");
        Status = HoldStatus.Expired;
        ResolvedAtUtc = nowUtc;
    }

    internal void Capture(TransactionId transactionId, DateTime nowUtc)
    {
        EnsureActive("captured");
        Status = HoldStatus.Captured;
        CaptureTransactionId = transactionId;
        ResolvedAtUtc = nowUtc;
    }

    private void EnsureActive(string operation)
    {
        if (Status != HoldStatus.Active)
        {
            throw new InvalidHoldStateException(Id, Status.ToString(), operation);
        }
    }
}
