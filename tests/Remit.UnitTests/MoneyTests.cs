using Remit.Domain.Common;
using Remit.Domain.ValueObjects;

namespace Remit.UnitTests;

public class CurrencyTests
{
    [Theory]
    [InlineData("gbp", "GBP")]
    [InlineData("  usd  ", "USD")]
    [InlineData("EUR", "EUR")]
    public void Normalises_to_upper_case_and_trims(string input, string expected) =>
        Assert.Equal(expected, Currency.From(input).Code);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("GB")]
    [InlineData("GBPP")]
    [InlineData("G8P")]
    public void Rejects_anything_that_is_not_three_letters(string input) =>
        Assert.Throws<InvalidValueException>(() => Currency.From(input));

    [Fact]
    public void Compares_by_value_not_reference() =>
        Assert.Equal(Currency.From("GBP"), Currency.From("gbp"));
}

public class MoneyTests
{
    [Fact]
    public void Rejects_precision_finer_than_four_decimal_places()
    {
        // Rounding silently would lose a fraction of a penny on every payment,
        // and those fractions are exactly what a ledger is supposed to catch.
        Assert.Throws<InvalidValueException>(() => Money.Of(1.000005m, "GBP"));
    }

    [Fact]
    public void Accepts_amounts_at_the_storage_precision() =>
        Assert.Equal(1.0001m, Money.Of(1.0001m, "GBP").Amount);

    [Fact]
    public void Refuses_to_add_across_currencies()
    {
        var gbp = Money.Of(10m, "GBP");
        var usd = Money.Of(10m, "USD");

        Assert.Throws<CurrencyMismatchException>(() => gbp.Add(usd));
    }

    [Fact]
    public void Negate_flips_the_sign_and_keeps_the_currency()
    {
        var negated = Money.Of(10m, "GBP").Negate();

        Assert.Equal(-10m, negated.Amount);
        Assert.Equal(Currency.From("GBP"), negated.Currency);
    }
}
