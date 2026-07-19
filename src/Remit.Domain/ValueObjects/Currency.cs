using Remit.Domain.Common;

namespace Remit.Domain.ValueObjects;

/// <summary>
/// An ISO 4217 currency code.
///
/// Modelled as a type rather than a bare string so that a currency can never be
/// silently swapped for an account name or a country code, and so that the
/// zero-sum ledger invariant can be stated per currency.
/// </summary>
public sealed record Currency
{
    private Currency(string code) => Code = code;

    /// <summary>The three-letter code, always upper case.</summary>
    public string Code { get; }

    public static Currency From(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new InvalidValueException("Currency code is required.");
        }

        var normalised = code.Trim().ToUpperInvariant();

        if (normalised.Length != 3 || !normalised.All(char.IsAsciiLetterUpper))
        {
            throw new InvalidValueException(
                $"'{code}' is not a valid ISO 4217 currency code; expected three letters, e.g. GBP.");
        }

        return new Currency(normalised);
    }

    public override string ToString() => Code;
}
