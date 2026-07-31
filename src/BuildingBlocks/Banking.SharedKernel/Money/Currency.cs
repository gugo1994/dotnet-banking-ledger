namespace Banking.SharedKernel;

/// <summary>
/// An ISO-4217 currency.
/// </summary>
/// <remarks>
/// WHY <c>readonly record struct</c>:
/// a currency is a tiny (single string reference) immutable value with value equality.
/// A struct avoids a heap allocation for every Money instance, and <c>readonly</c> lets the
/// compiler skip defensive copies. <c>record</c> gives us <c>Equals</c>/<c>GetHashCode</c>/
/// <c>ToString</c>/<c>==</c> for free, generated over the fields.
///
/// THE STRUCT TRAP: C# always allows <c>default(Currency)</c> and you cannot intercept it -
/// a struct has no way to forbid its zero value. So <c>default</c> is modelled explicitly as
/// <see cref="Undefined"/> and every operation that requires a real currency validates first.
/// This is the single most common mistake when people move value objects from class to struct.
/// </remarks>
public readonly record struct Currency
{
    // Backing field is what the compiler-generated equality actually compares.
    private readonly string? _code;

    private Currency(string code) => _code = code;

    /// <summary>Uppercase ISO-4217 alphabetic code, e.g. "USD". Empty for <see cref="Undefined"/>.</summary>
    public string Code => _code ?? string.Empty;

    /// <summary>True when this is <c>default(Currency)</c> and therefore unusable.</summary>
    public bool IsUndefined => string.IsNullOrEmpty(_code);

    /// <summary>The zero value of the struct. Never valid in a financial operation.</summary>
    public static Currency Undefined => default;

    /// <summary>
    /// Number of decimal places the currency's minor unit uses ("exponent" in ISO-4217).
    /// JPY has 0 (there is no sen any more), KWD/BHD/JOD have 3, most others 2.
    /// </summary>
    public int MinorUnitDigits => _code is null ? 2 : MinorUnits.GetValueOrDefault(_code, 2);

    /// <summary>Smallest representable amount, e.g. 0.01 USD, 1 JPY, 0.001 KWD.</summary>
    public decimal SmallestUnit => MinorUnitDigits switch
    {
        0 => 1m,
        1 => 0.1m,
        2 => 0.01m,
        3 => 0.001m,
        _ => (decimal)Math.Pow(10, -MinorUnitDigits),
    };

    // A deliberately small allow-list. A real core-banking system loads the currency table
    // from a reference-data service; hard-coding it here keeps the sample self-contained and
    // makes "unknown currency" a hard failure instead of a silently accepted string.
    private static readonly Dictionary<string, int> MinorUnits = new(StringComparer.Ordinal)
    {
        ["USD"] = 2, ["EUR"] = 2, ["GBP"] = 2, ["CHF"] = 2, ["CAD"] = 2,
        ["AUD"] = 2, ["SEK"] = 2, ["NOK"] = 2, ["PLN"] = 2, ["CZK"] = 2,
        ["AMD"] = 2, ["GEL"] = 2, ["RUB"] = 2, ["TRY"] = 2, ["AED"] = 2,
        ["JPY"] = 0, ["KRW"] = 0,
        ["KWD"] = 3, ["BHD"] = 3, ["JOD"] = 3, ["TND"] = 3,
    };

    public static Currency Usd { get; } = new("USD");
    public static Currency Eur { get; } = new("EUR");
    public static Currency Gbp { get; } = new("GBP");
    public static Currency Amd { get; } = new("AMD");
    public static Currency Jpy { get; } = new("JPY");

    /// <summary>All currencies this build accepts. Exposed for validation and OpenAPI enums.</summary>
    public static IReadOnlyCollection<string> SupportedCodes => MinorUnits.Keys;

    /// <summary>Parses an ISO code, throwing <see cref="UnsupportedCurrencyException"/> when unknown.</summary>
    public static Currency FromCode(string? code)
    {
        if (!TryFromCode(code, out var currency))
        {
            throw new UnsupportedCurrencyException(code ?? "<null>");
        }

        return currency;
    }

    /// <summary>Non-throwing parse. Accepts any casing; normalises to uppercase.</summary>
    public static bool TryFromCode(string? code, out Currency currency)
    {
        currency = Undefined;
        if (string.IsNullOrWhiteSpace(code) || code.Length != 3)
        {
            return false;
        }

        var normalised = code.ToUpperInvariant();
        if (!MinorUnits.ContainsKey(normalised))
        {
            return false;
        }

        currency = new Currency(normalised);
        return true;
    }

    public override string ToString() => Code;
}
