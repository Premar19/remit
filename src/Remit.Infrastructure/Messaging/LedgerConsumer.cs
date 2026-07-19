using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Remit.Application.Abstractions;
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
    ILogger<LedgerConsumer> logger) : BackgroundService
{
    public const string ConsumerName = "LedgerConsumer";

    /// <summary>
    /// How many deliveries are handled at once.
    ///
    /// Greater than one deliberately. With the default of one the consumer is
    /// single-threaded, two payments from the same account can never collide, and the
    /// optimistic concurrency control would be dead code that looks correct.
    /// </summary>
    private const ushort DispatchConcurrency = 5;

    /// <summary>
    /// A losing writer re-reads and tries again. The limit exists because a genuinely
    /// hot account could otherwise retry indefinitely.
    /// </summary>
    private const int MaxConcurrencyAttempts = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Ledger consumer starting.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeUntilClosedAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "Ledger consumer disconnected; reconnecting shortly.");

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), timeProvider, stoppingToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        logger.LogInformation("Ledger consumer stopped.");
    }

    private async Task ConsumeUntilClosedAsync(CancellationToken stoppingToken)
    {
        var connection = await connections.GetConnectionAsync(stoppingToken).ConfigureAwait(false);

        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: false,
                publisherConfirmationTrackingEnabled: false,
                consumerDispatchConcurrency: DispatchConcurrency),
            cancellationToken: stoppingToken).ConfigureAwait(false);

        await RabbitMqTopology
            .DeclareAsync(channel, options.Value.Exchange, stoppingToken)
            .ConfigureAwait(false);

        await channel.BasicQosAsync(0, prefetchCount: 10, global: false, stoppingToken)
            .ConfigureAwait(false);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => HandleDeliveryAsync(channel, delivery, stoppingToken);

        // autoAck false: the broker keeps the message until the work has committed.
        await channel.BasicConsumeAsync(
            RabbitMqTopology.LedgerQueue,
            autoAck: false,
            consumer,
            stoppingToken).ConfigureAwait(false);

        logger.LogInformation(
            "Ledger consumer listening on {Queue} with dispatch concurrency {Concurrency}.",
            RabbitMqTopology.LedgerQueue,
            DispatchConcurrency);

        while (!stoppingToken.IsCancellationRequested && channel.IsOpen)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task HandleDeliveryAsync(
        IChannel channel,
        BasicDeliverEventArgs delivery,
        CancellationToken cancellationToken)
    {
        try
        {
            var typeName = delivery.BasicProperties.Type ?? string.Empty;
            var payload = Encoding.UTF8.GetString(delivery.Body.Span);

            if (DomainEventContracts.Deserialize(typeName, payload) is PaymentRequested requested)
            {
                await ApplyWithRetryAsync(requested, cancellationToken).ConfigureAwait(false);
            }

            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "Failed to apply ledger for message {MessageId}.",
                delivery.BasicProperties.MessageId);

            // requeue: false for now. Retry with backoff and dead-lettering arrives
            // in the next step.
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task ApplyWithRetryAsync(PaymentRequested requested, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ApplyOnceAsync(requested, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (DuplicateKeyException)
            {
                // The ProcessedMessage insert collided, so this message has already
                // been applied. Nothing to undo: the transaction that would have
                // double-posted was rejected in its entirety.
                logger.LogInformation(
                    "Message {EventId} was already handled by {Consumer}; skipping duplicate.",
                    requested.EventId,
                    ConsumerName);

                return;
            }
            catch (ConcurrencyConflictException) when (attempt < MaxConcurrencyAttempts)
            {
                // Another transaction changed one of the accounts after this one read
                // it, so the balance this decision was based on is stale. Discard the
                // work and redo it against fresh state; the next attempt gets its own
                // scope and therefore its own DbContext.
                logger.LogInformation(
                    "Concurrency conflict applying payment {PaymentId} (attempt {Attempt}); retrying.",
                    requested.PaymentId,
                    attempt);
            }
        }
    }

    private async Task ApplyOnceAsync(PaymentRequested requested, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<RemitDbContext>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        // Claim the message before doing anything else.
        //
        // This row is inserted in the same transaction as the postings below, so
        // "this message was handled" and the handling itself commit together or not
        // at all. A duplicate delivery violates the (MessageId, ConsumerName) primary
        // key and the database rejects the entire transaction, which is what makes
        // at-least-once delivery harmless. Checking first and inserting afterwards
        // would leave a window where two deliveries both pass the check.
        context.ProcessedMessages.Add(ProcessedMessage.Create(
            requested.EventId,
            ConsumerName,
            timeProvider.GetUtcNow()));

        var payment = await context.Payments
            .FirstOrDefaultAsync(candidate => candidate.Id == requested.PaymentId, cancellationToken)
            .ConfigureAwait(false);

        if (payment is null)
        {
            logger.LogWarning("Payment {PaymentId} no longer exists; recording as handled.", requested.PaymentId);
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        // Defence in depth. The ProcessedMessage claim above is the real guarantee;
        // this catches a second, distinct message arriving for the same payment.
        if (payment.Status != PaymentStatus.Pending)
        {
            logger.LogInformation(
                "Payment {PaymentId} is already {Status}; recording message as handled.",
                payment.Id,
                payment.Status);

            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var source = await context.Accounts
            .FirstAsync(account => account.Id == requested.SourceAccountId, cancellationToken)
            .ConfigureAwait(false);

        var destination = await context.Accounts
            .FirstAsync(account => account.Id == requested.DestinationAccountId, cancellationToken)
            .ConfigureAwait(false);

        var amount = Money.Of(requested.Amount, requested.CurrencyCode);
        var now = timeProvider.GetUtcNow();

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
            payment.MarkFailed(
                $"Insufficient funds: balance is {balance} but {amount} was requested.", now);

            logger.LogInformation("Payment {PaymentId} failed: insufficient funds.", payment.Id);
        }
        else
        {
            var entries = Ledger.Transfer(payment.Id, source, destination, amount, now);

            context.LedgerEntries.AddRange(entries);
            payment.MarkSettled(now);

            logger.LogInformation("Payment {PaymentId} settled for {Amount}.", payment.Id, amount);
        }

        // One transaction: the ProcessedMessage claim, the ledger entries, the
        // payment's new status, and the outcome event written to the outbox.
        await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
