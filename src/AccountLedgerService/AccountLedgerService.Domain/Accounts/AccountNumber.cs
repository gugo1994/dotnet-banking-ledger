using System.Globalization;
using System.Text.RegularExpressions;
using Banking.SharedKernel;

namespace AccountLedgerService.Domain.Accounts;

/// <summary>
/// A customer-visible account number.
/// </summary>
/// <remarks>
/// <para>Format used here: <c>{2-letter country}{2 check digits}BANK{12 digits}</c>, an
/// IBAN-shaped but deliberately non-real identifier (mod-97 check digits like ISO-13616 so that a
/// mistyped digit is rejected client-side instead of routing money to a stranger).</para>
/// <para><c>readonly record struct</c>: immutable, value-compared, one string field.
/// <see cref="Masked"/> is what goes into logs, Kafka payloads and notifications - never
/// <see cref="Value"/>.</para>
/// </remarks>
public readonly partial record struct AccountNumber
{
    private const string BankCode = "BANK";
    private readonly string? _value;

    private AccountNumber(string value) => _value = value;

    public string Value => _value ?? string.Empty;

    public bool IsUndefined => string.IsNullOrEmpty(_value);

    /// <summary>The only representation allowed to leave the service boundary.</summary>
    public string Masked => Masking.MaskAccountNumber(Value);

    public static AccountNumber Parse(string? value)
    {
        if (!TryParse(value, out var number))
        {
            throw new InvalidAccountNumberException(value ?? "<null>");
        }

        return number;
    }

    public static bool TryParse(string? value, out AccountNumber number)
    {
        number = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var candidate = value.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        if (!AccountNumberPattern().IsMatch(candidate) || !HasValidCheckDigits(candidate))
        {
            return false;
        }

        number = new AccountNumber(candidate);
        return true;
    }

    /// <summary>
    /// Generates a new account number for a country, deriving valid mod-97 check digits.
    /// </summary>
    /// <param name="countryCode">ISO-3166 alpha-2, e.g. "AM".</param>
    /// <param name="serial">12-digit branch/serial part. Callers pass a monotonic sequence.</param>
    public static AccountNumber Generate(string countryCode, long serial)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(countryCode);
        ArgumentOutOfRangeException.ThrowIfNegative(serial);

        var country = countryCode.ToUpperInvariant();
        var body = string.Concat(BankCode, serial.ToString("D12", CultureInfo.InvariantCulture));
        var check = ComputeCheckDigits(country, body);
        return new AccountNumber(string.Concat(country, check, body));
    }

    private static bool HasValidCheckDigits(string candidate) =>
        ComputeCheckDigits(candidate[..2], candidate[4..]) == candidate.Substring(2, 2);

    /// <summary>ISO-13616 mod-97-10: rearrange, letters -> numbers, 98 - (n mod 97).</summary>
    private static string ComputeCheckDigits(string country, string body)
    {
        // "00" placeholder for the check digits, per the standard.
        var rearranged = string.Concat(body, country, "00");

        var remainder = 0;
        foreach (var c in rearranged)
        {
            // A=10 ... Z=35 expands to two decimal digits; digits contribute one.
            if (char.IsAsciiDigit(c))
            {
                remainder = ((remainder * 10) + (c - '0')) % 97;
            }
            else
            {
                var numeric = c - 'A' + 10;
                remainder = ((remainder * 100) + numeric) % 97;
            }
        }

        var check = 98 - remainder;
        return check.ToString("D2", CultureInfo.InvariantCulture);
    }

    public override string ToString() => Masked;

    [GeneratedRegex("^[A-Z]{2}[0-9]{2}BANK[0-9]{12}$", RegexOptions.CultureInvariant)]
    private static partial Regex AccountNumberPattern();
}

public sealed class InvalidAccountNumberException(string value)
    : InputValidationException("invalid_account_number", $"'{Masking.MaskAccountNumber(value)}' is not a valid account number.");
