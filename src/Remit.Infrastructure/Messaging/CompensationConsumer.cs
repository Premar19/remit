using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Remit.Domain.Common;
using Remit.Domain.Ledgers;
using Remit.Domain.Payments.Events;
using Remit.Infrastructure.Persistence;

namespace Remit.Infrastructure.Messaging;

/// <summary>
/// Undoes a reversed payment by posting compensating entries.
///
/// It never deletes the original postings. Accounting corrects by addition: the
/// reversing entries cancel the originals so the net balance is restored, while both
/// sides stay visible and the audit trail remains intact. That is the difference
/// between a reversal and pretending the payment never happened.
/// </summary>
public sealed class CompensationConsumer(
    RabbitMqConnectionProvider connections,
    IServiceScopeFactory scopeFactory,
    IOptions<RabbitMqOptions> options,
    TimeProvider timeProvider,
    ILogger<CompensationConsumer> logger)
    : MessageConsumerBase(connections, scopeFactory, options, timeProvider, logger)
{
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<CompensationConsumer> _logger = logger;

    protected override string QueueName => RabbitMqTopology.CompensationQueue;

    protected override string ConsumerName => nameof(CompensationConsumer);

    protected override async Task ApplyAsync(
        IDomainEvent domainEvent,
        RemitDbContext context,
        CancellationToken cancellationToken)
    {
        if (domainEvent is not PaymentReversed reversed)
        {
            return;
        }

        var payment = await context.Payments
            .FirstOrDefaultAsync(candidate => candidate.Id == reversed.PaymentId, cancellationToken)
            .ConfigureAwait(false);

        if (payment is null)
        {
            _logger.LogWarning("Payment {PaymentId} no longer exists; recording as handled.", reversed.PaymentId);
            return;
        }

        // The original postings are the ones that are not themselves reversals.
        var original = await context.LedgerEntries
            .Where(entry => entry.PaymentId == payment.Id && entry.ReversalOfEntryId == null)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (original.Count == 0)
        {
            // A reversal was requested for a payment that never posted entries. Nothing
            // to compensate; the claim is still saved so the message is not redelivered.
            _logger.LogWarning("Payment {PaymentId} has no entries to reverse.", payment.Id);
            return;
        }

        // Defence in depth alongside the message claim: if compensating entries already
        // exist, this reversal has been applied and must not be doubled.
        var alreadyReversed = await context.LedgerEntries
            .AnyAsync(entry => entry.PaymentId == payment.Id && entry.ReversalOfEntryId != null, cancellationToken)
            .ConfigureAwait(false);

        if (alreadyReversed)
        {
            _logger.LogInformation("Payment {PaymentId} was already compensated; skipping.", payment.Id);
            return;
        }

        var source = await context.Accounts
            .FirstAsync(account => account.Id == payment.SourceAccountId, cancellationToken)
            .ConfigureAwait(false);

        var destination = await context.Accounts
            .FirstAsync(account => account.Id == payment.DestinationAccountId, cancellationToken)
            .ConfigureAwait(false);

        var reversals = Ledger.Reverse(original, source, destination, _timeProvider.GetUtcNow());

        context.LedgerEntries.AddRange(reversals);

        _logger.LogInformation(
            "Payment {PaymentId} compensated with {Count} reversing entries.",
            payment.Id,
            reversals.Count);
    }
}
