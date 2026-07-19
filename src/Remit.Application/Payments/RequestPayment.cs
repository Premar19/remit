using Remit.Application.Abstractions;
using Remit.Domain.Payments;
using Remit.Domain.ValueObjects;

namespace Remit.Application.Payments;

public sealed record RequestPaymentCommand(
    string IdempotencyKey,
    Guid SourceAccountId,
    Guid DestinationAccountId,
    decimal Amount,
    string Currency);

/// <param name="WasAlreadyRequested">
/// True when this request replayed an earlier one. The API returns 200 rather than
/// 202 in that case, so a client can tell "accepted just now" from "accepted before".
/// </param>
public sealed record RequestPaymentResult(Guid PaymentId, PaymentStatus Status, bool WasAlreadyRequested);

/// <summary>
/// Accepts a payment request and records it durably. It does not move any money.
///
/// The entire point of this handler is to finish fast and commit exactly two rows:
/// the pending payment, and the outbox message announcing it. Everything expensive
/// or failure-prone happens later, in a consumer, driven by that message.
/// </summary>
public sealed class RequestPaymentHandler(
    IAccountRepository accounts,
    IPaymentRepository payments,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider)
{
    public async Task<RequestPaymentResult> HandleAsync(
        RequestPaymentCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        // Fast path: this key has been seen before, so return the original payment
        // rather than creating a second one.
        var alreadyRequested = await payments
            .FindByIdempotencyKeyAsync(command.IdempotencyKey, cancellationToken)
            .ConfigureAwait(false);

        if (alreadyRequested is not null)
        {
            return Replay(alreadyRequested);
        }

        var source = await accounts.FindAsync(command.SourceAccountId, cancellationToken).ConfigureAwait(false)
            ?? throw new AccountNotFoundException(command.SourceAccountId);

        var destination = await accounts.FindAsync(command.DestinationAccountId, cancellationToken).ConfigureAwait(false)
            ?? throw new AccountNotFoundException(command.DestinationAccountId);

        // The domain decides whether this is a legal payment. Note what is not
        // checked: the balance. A balance is only meaningful inside the transaction
        // that posts the entries, and that happens later in the ledger consumer.
        var amount = Money.Of(command.Amount, command.Currency);
        var payment = Payment.Request(
            command.IdempotencyKey,
            source,
            destination,
            amount,
            timeProvider.GetUtcNow());

        payments.Add(payment);

        try
        {
            // One call, one transaction: the payment row and the outbox row.
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DuplicateKeyException)
        {
            // Two requests carrying the same key raced past the check above. The
            // unique index let exactly one insert succeed; this is the loser, so
            // return the winner's payment. Checking first is an optimisation, but
            // the index is the actual guarantee.
            var winner = await payments
                .FindByIdempotencyKeyAsync(command.IdempotencyKey, cancellationToken)
                .ConfigureAwait(false);

            if (winner is null)
            {
                throw;
            }

            return Replay(winner);
        }

        return new RequestPaymentResult(payment.Id, payment.Status, WasAlreadyRequested: false);
    }

    private static RequestPaymentResult Replay(Payment payment) =>
        new(payment.Id, payment.Status, WasAlreadyRequested: true);
}
