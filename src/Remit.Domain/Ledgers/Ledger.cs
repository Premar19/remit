using Remit.Domain.Accounts;
using Remit.Domain.Common;
using Remit.Domain.ValueObjects;

namespace Remit.Domain.Ledgers;

/// <summary>
/// The double-entry rules. Every way of creating entries lives here, so the
/// zero-sum invariant is guaranteed by construction rather than by remembering
/// to check it at each call site.
/// </summary>
public static class Ledger
{
    /// <summary>
    /// Posts a transfer as a matched debit and credit.
    ///
    /// Both account rows are touched as part of this call. That is not incidental:
    /// balances are derived by summing entries, so without writing to the account
    /// rows the optimistic concurrency token would never be checked and concurrent
    /// payments could both pass the same funds check. See <see cref="Account.RowVersion"/>.
    /// </summary>
    public static IReadOnlyList<LedgerEntry> Transfer(
        Guid paymentId,
        Account source,
        Account destination,
        Money amount,
        DateTimeOffset occurredAt)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(amount);

        if (!amount.IsPositive)
        {
            throw new InvalidValueException($"Transfer amount must be positive but was {amount}.");
        }

        if (source.Id == destination.Id)
        {
            throw new InvalidValueException("Source and destination accounts must differ.");
        }

        if (source.Currency != destination.Currency)
        {
            throw new CurrencyMismatchException(
                $"Source account is held in {source.Currency} but the destination account is held in " +
                $"{destination.Currency}. Cross-currency postings are not supported.");
        }

        if (amount.Currency != source.Currency)
        {
            throw new CurrencyMismatchException(
                $"Posting amount is in {amount.Currency} but both accounts are held in {source.Currency}.");
        }

        source.RecordLedgerActivity(occurredAt);
        destination.RecordLedgerActivity(occurredAt);

        return
        [
            new LedgerEntry(source.Id, paymentId, -amount.Amount, amount.Currency, occurredAt),
            new LedgerEntry(destination.Id, paymentId, amount.Amount, amount.Currency, occurredAt),
        ];
    }

    /// <summary>
    /// Produces compensating entries that cancel the given postings.
    ///
    /// The originals are left untouched. Accounting corrects by addition, never by
    /// erasure, and the audit trail depends on both sides remaining visible.
    /// </summary>
    public static IReadOnlyList<LedgerEntry> Reverse(
        IEnumerable<LedgerEntry> original,
        Account source,
        Account destination,
        DateTimeOffset occurredAt)
    {
        ArgumentNullException.ThrowIfNull(original);

        var reversals = original.Select(entry => entry.Reverse(occurredAt)).ToList();

        if (reversals.Count == 0)
        {
            throw new InvalidValueException("There are no entries to reverse.");
        }

        source.RecordLedgerActivity(occurredAt);
        destination.RecordLedgerActivity(occurredAt);

        return reversals;
    }

    /// <summary>Sums the given entries for one currency. This is how a balance is obtained.</summary>
    public static Money Balance(IEnumerable<LedgerEntry> entries, Currency currency)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var total = entries
            .Where(entry => entry.Currency == currency)
            .Sum(entry => entry.Amount);

        return Money.Of(total, currency);
    }

    /// <summary>
    /// True when the entries sum to zero in every currency they touch.
    ///
    /// The check is per currency deliberately: summing across currencies would let
    /// a 100 GBP debit appear to cancel a 100 USD credit.
    /// </summary>
    public static bool IsBalanced(IEnumerable<LedgerEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        return entries
            .GroupBy(entry => entry.Currency)
            .All(group => group.Sum(entry => entry.Amount) == 0m);
    }

    /// <summary>Throws unless the entries sum to zero in every currency.</summary>
    public static void AssertBalanced(IEnumerable<LedgerEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        foreach (var group in entries.GroupBy(entry => entry.Currency))
        {
            var total = group.Sum(entry => entry.Amount);

            if (total != 0m)
            {
                throw new LedgerNotBalancedException(
                    $"Ledger entries in {group.Key} sum to {total} but must sum to zero.");
            }
        }
    }

    /// <summary>Throws when the balance will not cover the amount. Overdrafts are not permitted.</summary>
    public static void AssertSufficientFunds(Money balance, Money amount)
    {
        ArgumentNullException.ThrowIfNull(balance);
        ArgumentNullException.ThrowIfNull(amount);

        if (balance.IsLessThan(amount))
        {
            throw new InsufficientFundsException(
                $"Balance of {balance} will not cover a payment of {amount}.");
        }
    }
}
