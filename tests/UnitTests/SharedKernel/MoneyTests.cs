using Banking.SharedKernel;
using Xunit;

namespace UnitTests.SharedKernel;

/// <summary>
/// Money is the type every other financial rule is built on, so it gets the most paranoid tests.
/// </summary>
public sealed class MoneyTests
{
    [Fact]
    public void Create_normalises_scale_so_equal_amounts_compare_equal()
    {
        var a = Money.Create(10m, Currency.Usd);
        var b = Money.Create(10.00m, Currency.Usd);

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
    }

    [Fact]
    public void Create_rejects_more_decimals_than_the_currency_allows()
    {
        // Silent rounding is how money disappears - this must throw, not round.
        var ex = Assert.Throws<InvalidMoneyException>(() => Money.Create(10.005m, Currency.Usd));
        Assert.Equal("invalid_money", ex.ErrorCode);
    }

    [Fact]
    public void Create_accepts_trailing_zeros_because_no_precision_is_lost()
    {
        // REGRESSION. PostgreSQL numeric(19,4) returns scale-4 decimals, and decimal addition
        // keeps the LARGER operand's scale: 0.0000m + 1000.00m == 1000.0000m. A purely syntactic
        // "too many decimal places" check rejected every balance read back from the database.
        var fromDatabase = Money.Create(1000.0000m, Currency.Usd);

        Assert.Equal(Money.Create(1000m, Currency.Usd), fromDatabase);
        Assert.Equal("1000.00 USD", fromDatabase.ToString());
    }

    [Fact]
    public void Arithmetic_normalises_scale_so_balances_do_not_grow_trailing_zeros()
    {
        var opening = Money.Create(0.0000m, Currency.Usd);

        var afterDeposit = opening + Money.Create(1000.00m, Currency.Usd);

        Assert.Equal("1000.00 USD", afterDeposit.ToString());
    }

    [Fact]
    public void Create_respects_currency_specific_minor_units()
    {
        Assert.Throws<InvalidMoneyException>(() => Money.Create(100.50m, Currency.Jpy)); // JPY has 0 dp
        Assert.Equal(100m, Money.Create(100m, Currency.Jpy).Amount);
        Assert.Equal(3, Currency.FromCode("KWD").MinorUnitDigits);
        Assert.Equal(1.234m, Money.Create(1.234m, Currency.FromCode("KWD")).Amount);
    }

    [Fact]
    public void Round_uses_bankers_rounding_to_avoid_systematic_upward_bias()
    {
        // 2.5 -> 2 and 3.5 -> 4: midpoints go to the nearest EVEN value, so the bias cancels.
        Assert.Equal(0.02m, Money.Round(0.025m, Currency.Usd).Amount);
        Assert.Equal(0.04m, Money.Round(0.035m, Currency.Usd).Amount);
    }

    [Fact]
    public void Arithmetic_across_currencies_throws_rather_than_silently_producing_nonsense()
    {
        var usd = Money.Create(10m, Currency.Usd);
        var eur = Money.Create(10m, Currency.Eur);

        var ex = Assert.Throws<CurrencyMismatchException>(() => usd + eur);
        Assert.Equal("USD", ex.Expected);
        Assert.Equal("EUR", ex.Actual);
        Assert.Throws<CurrencyMismatchException>(() => usd - eur);
        Assert.Throws<CurrencyMismatchException>(() => usd > eur);
        Assert.Throws<CurrencyMismatchException>(() => usd.CompareTo(eur));
    }

    [Fact]
    public void Default_money_is_unusable_and_says_so()
    {
        Money uninitialised = default;

        Assert.True(uninitialised.IsUndefined);
        var ex = Assert.Throws<InvalidMoneyException>(() => uninitialised + Money.Create(1m, Currency.Usd));
        Assert.Contains("default(Money)", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Decimal_is_exact_where_double_is_not()
    {
        // The whole reason this type exists: 0.1 + 0.2 == 0.3 must hold.
        var sum = Money.Create(0.1m, Currency.Usd) + Money.Create(0.2m, Currency.Usd);
        Assert.Equal(Money.Create(0.3m, Currency.Usd), sum);
        Assert.NotEqual(0.3d, 0.1d + 0.2d); // the double version does not
    }

    [Fact]
    public void Summing_many_small_amounts_does_not_drift()
    {
        var total = Money.Zero(Currency.Usd);
        for (var i = 0; i < 10_000; i++)
        {
            total += Money.Create(0.01m, Currency.Usd);
        }

        Assert.Equal(Money.Create(100m, Currency.Usd), total);
    }

    [Theory]
    [InlineData(10.00, 3, "3.34,3.33,3.33")]
    [InlineData(0.05, 3, "0.02,0.02,0.01")]
    [InlineData(100.00, 4, "25.00,25.00,25.00,25.00")]
    public void Allocate_splits_without_losing_or_inventing_cents(decimal amount, int parts, string expected)
    {
        var money = Money.Create(amount, Currency.Usd);

        var shares = money.Allocate(parts);

        Assert.Equal(expected, string.Join(',', shares.Select(s => s.Amount.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))));
        Assert.Equal(money, Money.Sum(shares, Currency.Usd));
    }

    [Fact]
    public void Allocate_of_a_negative_amount_still_sums_back_exactly()
    {
        var money = Money.Create(-10m, Currency.Usd);

        var shares = money.Allocate(3);

        Assert.Equal(money, Money.Sum(shares, Currency.Usd));
    }

    [Fact]
    public void Comparison_operators_work_within_a_currency()
    {
        var small = Money.Create(5m, Currency.Usd);
        var large = Money.Create(50m, Currency.Usd);

        Assert.True(small < large);
        Assert.True(large > small);
        Assert.True(small <= Money.Create(5m, Currency.Usd));
        Assert.True(small >= Money.Create(5m, Currency.Usd));
    }

    [Fact]
    public void ToString_includes_the_currency_and_the_right_number_of_decimals()
    {
        Assert.Equal("1250.00 USD", Money.Create(1250m, Currency.Usd).ToString());
        Assert.Equal("1250 JPY", Money.Create(1250m, Currency.Jpy).ToString());
    }
}

public sealed class CurrencyTests
{
    [Fact]
    public void FromCode_is_case_insensitive_and_normalises_to_uppercase()
    {
        Assert.Equal(Currency.Usd, Currency.FromCode("usd"));
        Assert.Equal("USD", Currency.FromCode("Usd").Code);
    }

    [Fact]
    public void Unknown_or_malformed_codes_are_rejected()
    {
        Assert.Throws<UnsupportedCurrencyException>(() => Currency.FromCode("XYZ"));
        Assert.Throws<UnsupportedCurrencyException>(() => Currency.FromCode("US"));
        Assert.Throws<UnsupportedCurrencyException>(() => Currency.FromCode(null));
        Assert.False(Currency.TryFromCode("ZZZ", out _));
    }

    [Fact]
    public void Default_currency_is_explicitly_undefined()
    {
        Assert.True(Currency.Undefined.IsUndefined);
        Assert.True(default(Currency).IsUndefined);
        Assert.False(Currency.Usd.IsUndefined);
    }
}
