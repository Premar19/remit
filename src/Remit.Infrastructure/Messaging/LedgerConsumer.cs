using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Remit.Domain.Common;
using Remit.Domain.Ledgers;
using Remit.Domain.Payments;
using Remit.Domain.Payments.Events;
using Remit.Domain.ValueObjects;
using Remit.Infrastructure.Persistence;

namespace Remit.Infrastructure.Messaging;

/// <summary>
/// Applies double-entry postings for accepted payments.
///
/// The payment's status transition happens here too, in the same transaction as the
/// entries, rather than in a separate status consumer. Splitting them would allow a
/// payment to read as Settled before its entries existed; keeping them together
/// makes "money moved" and "the payment says money moved" a single fact.
/// </summary>
public sealed class LedgerConsumer(
    RabbitMqConnectionProvider connections,
    IServiceScopeFactory scopeFactory,
    IOptions<RabbitMqOptions> options,
    TimeProvider timeProvider,
    ILogger<LedgerConsumer> logger)
    : MessageConsumerBase(connections, scopeFactory, options, timeProvider, logger)
{
    private readonly TimeProvider _timeProvider = timeProvider;
    private readonly ILogger<LedgerConsumer> _logger = logger;

    protected override string QueueName => RabbitMqTopology.LedgerQueue;

    protected override string ConsumerName => nameof(LedgerConsumer);

    protected override async Task ApplyAsync(
        IDomainEvent domainEvent,
        RemitDbContext context,
        CancellationToken cancellationToken)
    {
        if (domainEvent is not PaymentRequested requested)
        {
            return;
        }

        var payment = await context.Payments
            .FirstOrDefaultAsync(candidate => candidate.Id == requested.PaymentId, cancellationToken)
            .ConfigureAwait(false);

        if (payment is null)
        {
            _logger.LogWarning("Payment {PaymentId} no longer exists; recording as handled.", requested.PaymentId);
            return;
        }

        // Defence in depth. The message claim in the base is the real guarantee against
        // duplicates; this catches a second, distinct message arriving for one payment.
        if (payment.Status != PaymentStatus.Pending)
        {
            _logger.LogInformation("Payment {PaymentId} is already {Status}; skipping.", payment.Id, payment.Status);
            return;
        }

        var source = await context.Accounts
            .FirstAsync(account => account.Id == requested.SourceAccountId, cancellationToken)
            .ConfigureAwait(false);

        var destination = await context.Accounts
            .FirstAsync(account => account.Id == requested.DestinationAccountId, cancellationToken)
            .ConfigureAwait(false);

        var amount = Money.Of(requested.Amount, requested.CurrencyCode);
        var now = _timeProvider.GetUtcNow();

        // The balance is derived, never stored: sum every entry posted to this account.
        // This read is only trustworthy because Ledger.Transfer writes to the account
        // row, so a concurrent posting invalidates this transaction's RowVersion.
        var balanceTotal = await context.LedgerEntries
            .Where(entry => entry.AccountId == source.Id)
            .SumAsync(entry => entry.Amount, cancellationToken)
            .ConfigureAwait(false);

        var balance = Money.Of(balanceTotal, source.Currency);

        if (!source.AllowsOverdraft && balance.IsLessThan(amount))
        {
            payment.MarkFailed($"Insufficient funds: balance is {balance} but {amount} was requested.", now);
            _logger.LogInformation("Payment {PaymentId} failed: insufficient funds.", payment.Id);
        }
        else
        {
            var entries = Ledger.Transfer(payment.Id, source, destination, amount, now);

            context.LedgerEntries.AddRange(entries);
            payment.MarkSettled(now);

            _logger.LogInformation("Payment {PaymentId} settled for {Amount}.", payment.Id, amount);
        }
    }
}
