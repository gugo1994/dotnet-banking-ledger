using System.Globalization;

namespace Banking.SharedKernel;

/// <summary>
/// Redaction helpers for anything that leaves the process: logs, Kafka payloads, notification
/// bodies, ProblemDetails.
/// </summary>
/// <remarks>
/// A full account number (or IBAN, or email) in a log line is a data-protection incident waiting
/// for a log aggregator breach. The rule in this codebase: <b>identifiers used for correlation are
/// opaque GUIDs; anything human-readable is masked before it crosses a process boundary.</b>
/// </remarks>
public static class Masking
{
    /// <summary>"AM82BANK0000001234" -> "**********1234". Keeps the last 4 for support calls.</summary>
    public static string MaskAccountNumber(string? accountNumber)
    {
        if (string.IsNullOrWhiteSpace(accountNumber))
        {
            return string.Empty;
        }

        const int visible = 4;
        if (accountNumber.Length <= visible)
        {
            return new string('*', accountNumber.Length);
        }

        return string.Concat(
            new string('*', accountNumber.Length - visible),
            accountNumber.AsSpan(accountNumber.Length - visible));
    }

    /// <summary>"alice.smith@bank.local" -> "a***h@bank.local".</summary>
    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return string.Empty;
        }

        var at = email.IndexOf('@', StringComparison.Ordinal);
        if (at <= 0)
        {
            return "***";
        }

        var local = email[..at];
        var domain = email[at..];
        return local.Length <= 2
            ? string.Concat("***", domain)
            : string.Create(
                CultureInfo.InvariantCulture,
                $"{local[0]}***{local[^1]}{domain}");
    }

    /// <summary>"+37491123456" -> "+374*****456".</summary>
    public static string MaskPhone(string? phone)
    {
        if (string.IsNullOrWhiteSpace(phone))
        {
            return string.Empty;
        }

        if (phone.Length <= 5)
        {
            return new string('*', phone.Length);
        }

        var prefix = phone[..Math.Min(4, phone.Length)];
        var suffix = phone[^3..];
        return string.Concat(prefix, new string('*', Math.Max(1, phone.Length - 7)), suffix);
    }
}
