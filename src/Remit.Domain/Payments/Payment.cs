using Remit.Domain.Accounts;
using Remit.Domain.Common;
using Remit.Domain.Payments.Events;
using Remit.Domain.ValueObjects;

namespace Remit.Domain.Payments;

/// <summary>
/// A request to move money between two accounts.
///
/// A payment is a record of intent, not of movement. It is accepted as
/// <see cref="PaymentStatus.Pending"/> and only reaches a terminal status once the
/// ledger has been applied asynchronously. Money itself lives in the ledger.
/// </summary>
public sealed class Payment : Entity
{
    // EF Core materialises through this.
    private Payment()
    {
        IdempotencyKey = null!;
        Currency = null!;
    }

    private Payment(
        string idempotencyKey,
        Guid sourceAccountId,
        Guid destinationAccountId,
        Money amount,
        DateTimeOffset createdAt)
    {
        Id = Guid.CreateVersion7();
        IdempotencyKey = idempotencyKey;
        SourceAccountId = sourceAccountId;
        DestinationAccountId = destinationAccountId;
        Amount = amount.Amount;
        Currency = amount.Currency;
        Status = PaymentStatus.Pending;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public Guid Id { get; private set; }

    /// <summary>
    /// Client-supplied key carrying a unique index. Retrying a request with the same
    /// key returns the original payment instead of creating a second one.
    /// </summary>
    public string IdempotencyKey { get; private set; }

    public Guid SourceAccountId { get; private set; }

    public Guid DestinationAccountId { get; private set; }

    /// <summary>Always positive. Direction is expressed by source and destination, not by sign.</summary>
    public decimal Amount { get; private set; }

    public Currency Currency { get; private set; }

    public PaymentStatus Status { get; private set; }

    /// <summary>Populated only for <see cref="PaymentStatus.Failed"/> and <see cref="PaymentStatus.Reversed"/>.</summary>
    public string? FailureReason { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public Money Money => Money.Of(Amount, Currency);

    public bool IsTerminal => Status is PaymentStatus.Settled or PaymentStatus.Failed or PaymentStatus.Reversed;

    /// <summary>
    /// Accepts a payment request, validating everything that can be known without
    /// touching the ledger. Funds are deliberately not checked here: a balance is
    /// only meaningful inside the transaction that posts the entries.
    /// </summary>
    public static Payment Request(
        string idempotencyKey,
        Account source,
        Account destination,
        Money amount,
        DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(amount);

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new InvalidValueException("An idempotency key is required.");
        }

        if (!amount.IsPositive)
        {
            throw new InvalidValueException($"Payment amount must be positive but was {amount}.");
        }

        if (source.Id == destination.Id)
        {
            throw new InvalidValueException("Source and destination accounts must differ.");
        }

        // Two distinct failures, reported separately so the caller knows which one
        // they hit: the accounts disagree with each other, or the amount disagrees
        // with the accounts.
        if (source.Currency != destination.Currency)
        {
            throw new CurrencyMismatchException(
                $"Source account is held in {source.Currency} but the destination account is held in " +
                $"{destination.Currency}. Cross-currency payments are not supported.");
        }

        if (amount.Currency != source.Currency)
        {
            throw new CurrencyMismatchException(
                $"Payment amount is in {amount.Currency} but both accounts are held in {source.Currency}.");
        }

        var payment = new Payment(idempotencyKey.Trim(), source.Id, destination.Id, amount, now);

        payment.Raise(new PaymentRequested(
            Guid.CreateVersion7(),
            now,
            payment.Id,
            payment.SourceAccountId,
            payment.DestinationAccountId,
            payment.Amount,
            payment.Currency.Code,
            payment.IdempotencyKey));

        return payment;
    }

    public void MarkSettled(DateTimeOffset now)
    {
        AssertCurrentStatusIs(PaymentStatus.Pending, PaymentStatus.Settled);

        Status = PaymentStatus.Settled;
        UpdatedAt = now;

        Raise(new PaymentSettled(Guid.CreateVersion7(), now, Id));
    }

    public void MarkFailed(string reason, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new InvalidValueException("A failure reason is required.");
        }

        AssertCurrentStatusIs(PaymentStatus.Pending, PaymentStatus.Failed);

        Status = PaymentStatus.Failed;
        FailureReason = reason.Trim();
        UpdatedAt = now;

        Raise(new PaymentFailed(Guid.CreateVersion7(), now, Id, FailureReason));
    }

    /// <summary>
    /// Marks a settled payment as undone. Only a settled payment can be reversed:
    /// there is nothing to compensate for if no entries were ever posted.
    /// </summary>
    public void MarkReversed(string reason, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new InvalidValueException("A reversal reason is required.");
        }

        AssertCurrentStatusIs(PaymentStatus.Settled, PaymentStatus.Reversed);

        Status = PaymentStatus.Reversed;
        FailureReason = reason.Trim();
        UpdatedAt = now;

        Raise(new PaymentReversed(Guid.CreateVersion7(), now, Id, FailureReason));
    }

    private void AssertCurrentStatusIs(PaymentStatus required, PaymentStatus target)
    {
        if (Status != required)
        {
            throw new InvalidStateTransitionException(
                $"Payment {Id} cannot move from {Status} to {target}; it must be {required}.");
        }
    }
}
