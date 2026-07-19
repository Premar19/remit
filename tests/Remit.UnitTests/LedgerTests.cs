using Remit.Domain.Common;
using Remit.Domain.Ledgers;
using Remit.Domain.ValueObjects;
using static Remit.UnitTests.TestAccounts;

namespace Remit.UnitTests;

public class LedgerTests
{
    [Fact]
    public void Transfer_posts_a_matched_debit_and_credit_that_sum_to_zero()
    {
        var source = GbpAccount("source");
        var destination = GbpAccount("destination");

        var entries = Ledger.Transfer(Guid.CreateVersion7(), source, destination, Gbp(100m), Now);

        Assert.Equal(2, entries.Count);
        Assert.Equal(0m, entries.Sum(entry => entry.Amount));
        Assert.Equal(-100m, entries.Single(entry => entry.AccountId == source.Id).Amount);
        Assert.Equal(100m, entries.Single(entry => entry.AccountId == destination.Id).Amount);
    }

    [Fact]
    public void Transfer_touches_both_account_rows()
    {
        // This is the guard for the optimistic concurrency trap. Balances are derived
        // by summing entries, so if posting entries left the Account rows untouched,
        // EF would never include RowVersion in the WHERE clause and two concurrent
        // payments could both pass the same funds check. If this test fails, the
        // parallel-overdraft integration test will fail too.
        var source = GbpAccount("source");
        var destination = GbpAccount("destination");

        Assert.Null(source.LastLedgerEntryAt);
        Assert.Null(destination.LastLedgerEntryAt);

        Ledger.Transfer(Guid.CreateVersion7(), source, destination, Gbp(100m), Now);

        Assert.Equal(Now, source.LastLedgerEntryAt);
        Assert.Equal(Now, destination.LastLedgerEntryAt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Transfer_rejects_non_positive_amounts(decimal amount)
    {
        var source = GbpAccount("source");
        var destination = GbpAccount("destination");

        Assert.Throws<InvalidValueException>(
            () => Ledger.Transfer(Guid.CreateVersion7(), source, destination, Gbp(amount), Now));
    }

    [Fact]
    public void Transfer_rejects_accounts_in_different_currencies()
    {
        var source = GbpAccount("source");
        var destination = UsdAccount("destination");

        Assert.Throws<CurrencyMismatchException>(
            () => Ledger.Transfer(Guid.CreateVersion7(), source, destination, Gbp(100m), Now));
    }

    [Fact]
    public void Transfer_rejects_an_account_paying_itself()
    {
        var account = GbpAccount("only");

        Assert.Throws<InvalidValueException>(
            () => Ledger.Transfer(Guid.CreateVersion7(), account, account, Gbp(100m), Now));
    }

    [Fact]
    public void Balance_is_the_sum_of_entries()
    {
        var source = GbpAccount("source");
        var destination = GbpAccount("destination");

        var first = Ledger.Transfer(Guid.CreateVersion7(), source, destination, Gbp(100m), Now);
        var second = Ledger.Transfer(Guid.CreateVersion7(), source, destination, Gbp(25m), Now);

        var destinationEntries = first.Concat(second).Where(entry => entry.AccountId == destination.Id);

        Assert.Equal(Gbp(125m), Ledger.Balance(destinationEntries, Currency.From("GBP")));
    }

    [Fact]
    public void Entries_must_balance_within_each_currency_not_across_them()
    {
        // A 100 GBP debit and a 100 USD credit naively sum to zero. Grouping by
        // currency is what stops that from looking like a balanced ledger.
        var gbpSource = GbpAccount("gbp source");
        var gbpDestination = GbpAccount("gbp destination");
        var usdSource = UsdAccount("usd source");
        var usdDestination = UsdAccount("usd destination");

        var gbpEntries = Ledger.Transfer(Guid.CreateVersion7(), gbpSource, gbpDestination, Gbp(100m), Now);
        var usdEntries = Ledger.Transfer(Guid.CreateVersion7(), usdSource, usdDestination, Usd(100m), Now);

        var mixed = new[]
        {
            gbpEntries.Single(entry => entry.IsDebit),
            usdEntries.Single(entry => entry.IsCredit),
        };

        Assert.Equal(0m, mixed.Sum(entry => entry.Amount));
        Assert.False(Ledger.IsBalanced(mixed));
        Assert.Throws<LedgerNotBalancedException>(() => Ledger.AssertBalanced(mixed));
    }

    [Fact]
    public void A_complete_set_of_transfers_is_balanced_in_every_currency()
    {
        var gbpSource = GbpAccount("gbp source");
        var gbpDestination = GbpAccount("gbp destination");
        var usdSource = UsdAccount("usd source");
        var usdDestination = UsdAccount("usd destination");

        var all = Ledger.Transfer(Guid.CreateVersion7(), gbpSource, gbpDestination, Gbp(100m), Now)
            .Concat(Ledger.Transfer(Guid.CreateVersion7(), usdSource, usdDestination, Usd(70m), Now))
            .ToList();

        Assert.True(Ledger.IsBalanced(all));
    }

    [Fact]
    public void Reversal_cancels_the_original_without_deleting_it()
    {
        var source = GbpAccount("source");
        var destination = GbpAccount("destination");
        var paymentId = Guid.CreateVersion7();

        var original = Ledger.Transfer(paymentId, source, destination, Gbp(100m), Now);
        var reversals = Ledger.Reverse(original, source, destination, Now.AddMinutes(5));

        // The originals still exist, and the combined set nets to zero per account.
        var combined = original.Concat(reversals).ToList();

        Assert.Equal(2, reversals.Count);
        Assert.True(Ledger.IsBalanced(combined));
        Assert.Equal(
            Gbp(0m),
            Ledger.Balance(combined.Where(e => e.AccountId == destination.Id), Currency.From("GBP")));
        Assert.All(reversals, entry => Assert.True(entry.IsReversal));
        Assert.All(original, entry => Assert.False(entry.IsReversal));
    }

    [Fact]
    public void Reversal_entries_point_back_at_what_they_reversed()
    {
        var source = GbpAccount("source");
        var destination = GbpAccount("destination");

        var original = Ledger.Transfer(Guid.CreateVersion7(), source, destination, Gbp(100m), Now);
        var reversals = Ledger.Reverse(original, source, destination, Now.AddMinutes(5));

        Assert.Equal(
            original.Select(entry => entry.Id).OrderBy(id => id),
            reversals.Select(entry => entry.ReversalOfEntryId!.Value).OrderBy(id => id));
    }

    [Fact]
    public void Sufficient_funds_check_rejects_a_payment_larger_than_the_balance()
    {
        Assert.Throws<InsufficientFundsException>(
            () => Ledger.AssertSufficientFunds(Gbp(99.99m), Gbp(100m)));
    }

    [Fact]
    public void Sufficient_funds_check_allows_spending_the_exact_balance()
    {
        Ledger.AssertSufficientFunds(Gbp(100m), Gbp(100m));
    }

    [Fact]
    public void Sufficient_funds_check_refuses_to_compare_across_currencies()
    {
        Assert.Throws<CurrencyMismatchException>(
            () => Ledger.AssertSufficientFunds(Gbp(100m), Usd(10m)));
    }
}
