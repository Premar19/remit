using Remit.Domain.Common;

namespace Remit.Domain.ValueObjects;

/// <summary>
/// An amount in a specific currency.
///
/// Amounts may be negative: a ledger entry's sign is what distinguishes a debit
/// from a credit, and keeping the sign in the amount is what lets "entries sum to
/// zero" be a single arithmetic check rather than a case analysis.
/// </summary>
public sealed record Money
{
    /// <summary>
    /// Money is persisted as decimal(19,4). Constructing a value with finer
    /// precision is rejected rather than rounded, so no fraction is ever lost
    /// quietly between the API and the ledger.
    /// </summary>
    public const int Scale = 4;

    private Money(decimal amount, Currency currency)
    {
        Amount = amount;
        Currency = currency;
    }

    public decimal Amount { get; }

    public Currency Currency { get; }

    public bool IsPositive => Amount > 0m;

    public bool IsZero => Amount == 0m;

    public static Money Of(decimal amount, Currency currency)
    {
        if (decimal.Round(amount, Scale) != amount)
        {
            throw new InvalidValueException(
                $"Amount {amount} has more than {Scale} decimal places and would lose precision when stored.");
        }

        return new Money(amount, currency);
    }

    public static Money Of(decimal amount, string currencyCode) => Of(amount, Currency.From(currencyCode));

    public static Money Zero(Currency currency) => new(0m, currency);

    public Money Negate() => new(-Amount, Currency);

    public Money Add(Money other)
    {
        AssertSameCurrency(other);
        return new Money(Amount + other.Amount, Currency);
    }

    public Money Subtract(Money other)
    {
        AssertSameCurrency(other);
        return new Money(Amount - other.Amount, Currency);
    }

    public bool IsLessThan(Money other)
    {
        AssertSameCurrency(other);
        return Amount < other.Amount;
    }

    private void AssertSameCurrency(Money other)
    {
        if (Currency != other.Currency)
        {
            throw new CurrencyMismatchException(
                $"Cannot combine {Currency} and {other.Currency}; amounts must share a currency.");
        }
    }

    public override string ToString() => $"{Amount.ToString($"F{Scale}")} {Currency}";
}
