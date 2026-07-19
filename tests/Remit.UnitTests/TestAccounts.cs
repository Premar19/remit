using Remit.Domain.Accounts;
using Remit.Domain.ValueObjects;

namespace Remit.UnitTests;

/// <summary>Small helpers so the tests read as statements about behaviour, not setup.</summary>
internal static class TestAccounts
{
    public static readonly DateTimeOffset Now = new(2026, 7, 18, 12, 0, 0, TimeSpan.Zero);

    public static Account GbpAccount(string name = "account") => Account.Open(name, Currency.From("GBP"));

    public static Account UsdAccount(string name = "account") => Account.Open(name, Currency.From("USD"));

    public static Money Gbp(decimal amount) => Money.Of(amount, "GBP");

    public static Money Usd(decimal amount) => Money.Of(amount, "USD");
}
