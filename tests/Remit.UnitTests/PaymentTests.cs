using Remit.Domain.Common;
using Remit.Domain.Payments;
using Remit.Domain.Payments.Events;
using static Remit.UnitTests.TestAccounts;

namespace Remit.UnitTests;

public class PaymentTests
{
    [Fact]
    public void A_requested_payment_starts_pending_and_has_moved_no_money()
    {
        var source = GbpAccount("source");
        var destination = GbpAccount("destination");

        var payment = Payment.Request("key-1", source, destination, Gbp(100m), Now);

        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.False(payment.IsTerminal);
        Assert.Null(payment.FailureReason);
        Assert.Equal(100m, payment.Amount);
    }

    [Fact]
    public void Requesting_a_payment_raises_the_event_the_outbox_will_carry()
    {
        var source = GbpAccount("source");
        var destination = GbpAccount("destination");

        var payment = Payment.Request("key-1", source, destination, Gbp(100m), Now);

        var raised = Assert.IsType<PaymentRequested>(Assert.Single(payment.DomainEvents));
        Assert.Equal(payment.Id, raised.PaymentId);
        Assert.Equal(source.Id, raised.SourceAccountId);
        Assert.Equal(destination.Id, raised.DestinationAccountId);
        Assert.Equal("GBP", raised.CurrencyCode);
        Assert.Equal(100m, raised.Amount);
    }

    [Fact]
    public void An_idempotency_key_is_required()
    {
        var source = GbpAccount("source");
        var destination = GbpAccount("destination");

        Assert.Throws<InvalidValueException>(
            () => Payment.Request("   ", source, destination, Gbp(100m), Now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-50)]
    public void The_amount_must_be_positive(decimal amount)
    {
        var source = GbpAccount("source");
        var destination = GbpAccount("destination");

        Assert.Throws<InvalidValueException>(
            () => Payment.Request("key-1", source, destination, Gbp(amount), Now));
    }

    [Fact]
    public void Accounts_must_share_a_currency()
    {
        var source = GbpAccount("source");
        var destination = UsdAccount("destination");

        Assert.Throws<CurrencyMismatchException>(
            () => Payment.Request("key-1", source, destination, Gbp(100m), Now));
    }

    [Fact]
    public void An_account_cannot_pay_itself()
    {
        var account = GbpAccount("only");

        Assert.Throws<InvalidValueException>(
            () => Payment.Request("key-1", account, account, Gbp(100m), Now));
    }

    [Fact]
    public void Settling_a_pending_payment_succeeds_and_raises_an_event()
    {
        var payment = Pending();
        payment.ClearDomainEvents();

        payment.MarkSettled(Now.AddSeconds(30));

        Assert.Equal(PaymentStatus.Settled, payment.Status);
        Assert.True(payment.IsTerminal);
        Assert.IsType<PaymentSettled>(Assert.Single(payment.DomainEvents));
    }

    [Fact]
    public void Settling_twice_is_rejected()
    {
        // Duplicate delivery is expected, so a repeated transition must be loud
        // rather than quietly applied a second time.
        var payment = Pending();
        payment.MarkSettled(Now);

        Assert.Throws<InvalidStateTransitionException>(() => payment.MarkSettled(Now));
    }

    [Fact]
    public void Failing_a_pending_payment_records_the_reason()
    {
        var payment = Pending();

        payment.MarkFailed("insufficient funds", Now);

        Assert.Equal(PaymentStatus.Failed, payment.Status);
        Assert.Equal("insufficient funds", payment.FailureReason);
    }

    [Fact]
    public void A_failure_reason_is_required()
    {
        var payment = Pending();

        Assert.Throws<InvalidValueException>(() => payment.MarkFailed("  ", Now));
    }

    [Fact]
    public void A_settled_payment_cannot_then_fail()
    {
        var payment = Pending();
        payment.MarkSettled(Now);

        Assert.Throws<InvalidStateTransitionException>(() => payment.MarkFailed("too late", Now));
    }

    [Fact]
    public void Only_a_settled_payment_can_be_reversed()
    {
        // Nothing was posted to the ledger, so there is nothing to compensate for.
        var payment = Pending();

        Assert.Throws<InvalidStateTransitionException>(() => payment.MarkReversed("downstream failure", Now));
    }

    [Fact]
    public void Reversing_a_settled_payment_records_the_reason_and_raises_an_event()
    {
        var payment = Pending();
        payment.MarkSettled(Now);
        payment.ClearDomainEvents();

        payment.MarkReversed("downstream failure", Now.AddMinutes(1));

        Assert.Equal(PaymentStatus.Reversed, payment.Status);
        Assert.Equal("downstream failure", payment.FailureReason);
        Assert.IsType<PaymentReversed>(Assert.Single(payment.DomainEvents));
    }

    private static Payment Pending() =>
        Payment.Request("key-1", GbpAccount("source"), GbpAccount("destination"), Gbp(100m), Now);
}
