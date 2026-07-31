using System.Globalization;

namespace AccountLedgerService.Domain.Transactions;

/// <summary>
/// Generates the short human-facing reference printed on statements, e.g. "WDR-20260730-6F3A2B".
/// </summary>
/// <remarks>
/// Deliberately NOT the transaction id: a GUID is unusable over the phone with a customer, and a
/// sequential number would leak the bank's daily volume. Date prefix + 6 random hex characters
/// gives ~16.7M values per type per day, which is enough for a per-day uniqueness index.
/// </remarks>
public static class TransactionReference
{
    public static string For(TransactionType type, DateTime nowUtc)
    {
        var prefix = type switch
        {
            TransactionType.Deposit => "DEP",
            TransactionType.Withdrawal => "WDR",
            TransactionType.InternalTransfer => "TRF",
            TransactionType.HoldPlacement => "HLD",
            TransactionType.HoldRelease => "HRL",
            TransactionType.HoldCapture => "HCP",
            TransactionType.Reversal => "REV",
            _ => "TXN",
        };

        var suffix = Random.Shared.Next(0, 0xFFFFFF).ToString("X6", CultureInfo.InvariantCulture);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{prefix}-{nowUtc:yyyyMMdd}-{suffix}");
    }
}
