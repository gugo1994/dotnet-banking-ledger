using System.Globalization;

namespace Banking.SharedKernel;

/// <summary>
/// An amount of money in a specific currency. Immutable, compared by value.
/// </summary>
/// <remarks>
/// <para><b>Why decimal and never double/float.</b> <c>double</c> is binary floating point:
/// 0.1 is not representable, so <c>0.1 + 0.2 != 0.3</c>. Summing a million transactions in
/// <c>double</c> drifts by cents, and cents that appear from nowhere are a regulatory incident.
/// <c>decimal</c> is a base-10 type with 28-29 significant digits and an explicit scale, so
/// 0.1 is exact. It maps to PostgreSQL <c>numeric</c> without loss.</para>
///
/// <para><b>Why a readonly record struct.</b> Money is small (a decimal plus a string reference),
/// immutable, and has value semantics: 10 USD from a deposit is the same value as 10 USD from a
/// transfer. Structs avoid an allocation per arithmetic step in ledger loops. As with
/// <see cref="Currency"/>, <c>default(Money)</c> exists and is guarded against explicitly.</para>
///
/// <para><b>Scale.</b> The factory refuses any amount that could not be represented in the
/// currency's minor unit WITHOUT changing its value (2 dp for USD, 0 for JPY, 3 for KWD).
/// Rounding is never implicit: callers who need it must say <see cref="Round"/> or
/// <see cref="Allocate"/>. Silent rounding is how money disappears. Trailing zeros are harmless
/// and are normalised away - see the remarks on <see cref="Create(decimal, Currency)"/>.</para>
///
/// <para><b>Precision limits.</b> Real banks sometimes need sub-minor-unit precision (FX rates,
/// interest accrual at 6+ dp). This type deliberately does not: it models *settled, postable*
/// amounts. An interest engine would compute in a higher-precision type and round to Money at
/// the posting boundary. See docs/03-domain-model.md.</para>
/// </remarks>
public readonly record struct Money : IComparable<Money>, IFormattable
{
    private readonly decimal _amount;
    private readonly Currency _currency;

    private Money(decimal amount, Currency currency)
    {
        _amount = amount;
        _currency = currency;
    }

    /// <summary>The numeric amount. May be negative (a contra posting, an overdrawn balance).</summary>
    public decimal Amount => _amount;

    public Currency Currency => _currency;

    /// <summary>True for <c>default(Money)</c>, which carries no currency and cannot be used.</summary>
    public bool IsUndefined => _currency.IsUndefined;

    public bool IsZero => _amount == 0m;

    public bool IsPositive => _amount > 0m;

    public bool IsNegative => _amount < 0m;

    /// <summary>Creates money, validating the currency and rejecting any loss of precision.</summary>
    /// <remarks>
    /// <para>The check is "would rounding to this currency's minor unit CHANGE the value?", not
    /// "does this literal have too many decimal places". The distinction matters more than it
    /// looks:</para>
    /// <list type="bullet">
    /// <item><c>10.005 USD</c> is rejected - rounding it to 10.00 or 10.01 silently loses half a
    /// cent, and that is how money quietly disappears.</item>
    /// <item><c>1000.0000 USD</c> is ACCEPTED and normalised to <c>1000.00</c> - the extra digits
    /// are zeros, so nothing is lost.</item>
    /// </list>
    /// <para>Trailing zeros are not hypothetical. <c>decimal</c> arithmetic keeps the LARGER
    /// scale of its operands (<c>0.0000m + 1000.00m == 1000.0000m</c>), and PostgreSQL
    /// <c>numeric(19,4)</c> hands back scale-4 values. A purely syntactic scale check therefore
    /// rejects perfectly valid balances the moment they come back from the database - which is
    /// exactly the bug this comment exists to stop someone reintroducing.</para>
    /// </remarks>
    /// <exception cref="InvalidMoneyException">Currency undefined, or the amount is too precise.</exception>
    public static Money Create(decimal amount, Currency currency)
    {
        if (currency.IsUndefined)
        {
            throw new InvalidMoneyException("Money requires a defined currency.");
        }

        var normalised = decimal.Round(amount, currency.MinorUnitDigits, MidpointRounding.ToEven);
        if (normalised != amount)
        {
            throw new InvalidMoneyException(
                $"Amount {amount.ToString(CultureInfo.InvariantCulture)} cannot be represented in " +
                $"{currency.Code}, which has {currency.MinorUnitDigits} decimal place(s): rounding it " +
                $"would change the value to {normalised.ToString(CultureInfo.InvariantCulture)}. " +
                "Use Money.Round if losing that precision is intended.");
        }

        // Normalise the scale so 10, 10.00 and 10.0000 are one value that hashes identically.
        return new Money(normalised, currency);
    }

    public static Money Create(decimal amount, string currencyCode) =>
        Create(amount, Currency.FromCode(currencyCode));

    public static Money Zero(Currency currency) => Create(0m, currency);

    /// <summary>Creates money by rounding to the currency's minor unit (banker's rounding).</summary>
    /// <remarks>
    /// <c>MidpointRounding.ToEven</c> ("banker's rounding") is the default across the financial
    /// industry and in IEEE-754: rounding .5 always upward introduces a systematic upward bias
    /// that shows up as real money over millions of postings. ToEven has zero expected bias.
    /// </remarks>
    public static Money Round(decimal amount, Currency currency) =>
        Create(decimal.Round(amount, currency.MinorUnitDigits, MidpointRounding.ToEven), currency);

    private void EnsureUsable()
    {
        if (_currency.IsUndefined)
        {
            throw new InvalidMoneyException(
                "This Money value is default(Money) and has no currency. " +
                "Construct it with Money.Create / Money.Zero.");
        }
    }

    private static void EnsureSameCurrency(in Money left, in Money right)
    {
        left.EnsureUsable();
        right.EnsureUsable();
        if (left._currency != right._currency)
        {
            throw new CurrencyMismatchException(left._currency.Code, right._currency.Code);
        }
    }

    /// <remarks>
    /// Routed through <see cref="Create(decimal, Currency)"/> rather than the private constructor
    /// so the result's SCALE is normalised. decimal addition keeps the larger operand's scale, so
    /// without this a chain of additions would slowly grow trailing zeros and surface them in JSON.
    /// </remarks>
    public Money Add(Money other)
    {
        EnsureSameCurrency(this, other);
        return Create(_amount + other._amount, _currency);
    }

    public Money Subtract(Money other)
    {
        EnsureSameCurrency(this, other);
        return Create(_amount - other._amount, _currency);
    }

    /// <summary>Multiplies by a dimensionless factor and rounds to the currency's minor unit.</summary>
    public Money MultiplyAndRound(decimal factor)
    {
        EnsureUsable();
        return Round(_amount * factor, _currency);
    }

    public Money Negate()
    {
        EnsureUsable();
        return new Money(-_amount, _currency);
    }

    public Money Abs()
    {
        EnsureUsable();
        return new Money(Math.Abs(_amount), _currency);
    }

    /// <summary>
    /// Splits this amount into <paramref name="parts"/> shares that sum EXACTLY back to it.
    /// </summary>
    /// <remarks>
    /// Naive division loses money: 10.00 USD / 3 = 3.33 three times = 9.99, one cent vanishes.
    /// The largest-remainder method distributes the leftover minor units one at a time, so the
    /// result is 3.34 / 3.33 / 3.33. Used for fee splitting and pro-rata allocation.
    /// </remarks>
    public IReadOnlyList<Money> Allocate(int parts)
    {
        EnsureUsable();
        ArgumentOutOfRangeException.ThrowIfLessThan(parts, 1);

        var unit = _currency.SmallestUnit;
        var totalUnits = decimal.ToInt64(decimal.Round(_amount / unit, 0, MidpointRounding.ToEven));
        var baseUnits = totalUnits / parts;
        var remainder = (int)Math.Abs(totalUnits % parts);
        var step = totalUnits < 0 ? -1 : 1;

        var result = new Money[parts];
        for (var i = 0; i < parts; i++)
        {
            var units = baseUnits + (i < remainder ? step : 0);
            result[i] = new Money(units * unit, _currency);
        }

        return result;
    }

    public static Money operator +(Money left, Money right) => left.Add(right);

    public static Money operator -(Money left, Money right) => left.Subtract(right);

    public static Money operator -(Money value) => value.Negate();

    public static bool operator >(Money left, Money right)
    {
        EnsureSameCurrency(left, right);
        return left._amount > right._amount;
    }

    public static bool operator <(Money left, Money right)
    {
        EnsureSameCurrency(left, right);
        return left._amount < right._amount;
    }

    public static bool operator >=(Money left, Money right)
    {
        EnsureSameCurrency(left, right);
        return left._amount >= right._amount;
    }

    public static bool operator <=(Money left, Money right)
    {
        EnsureSameCurrency(left, right);
        return left._amount <= right._amount;
    }

    public int CompareTo(Money other)
    {
        EnsureSameCurrency(this, other);
        return _amount.CompareTo(other._amount);
    }

    /// <summary>Sums a sequence, requiring a currency so an empty sequence still has one.</summary>
    public static Money Sum(IEnumerable<Money> values, Currency currency)
    {
        var total = Zero(currency);
        foreach (var value in values)
        {
            total = total.Add(value);
        }

        return total;
    }

    public override string ToString() => ToString(null, CultureInfo.InvariantCulture);

    public string ToString(string? format, IFormatProvider? formatProvider)
    {
        if (_currency.IsUndefined)
        {
            return "<undefined money>";
        }

        format ??= "F" + _currency.MinorUnitDigits.ToString(CultureInfo.InvariantCulture);
        return $"{_amount.ToString(format, formatProvider ?? CultureInfo.InvariantCulture)} {_currency.Code}";
    }
}
