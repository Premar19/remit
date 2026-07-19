using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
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
                // The broker may be down or restarting. Wait and reconnect rather
                // than letting the worker process fall over.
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

        await using var channel = await connection
            .CreateChannelAsync(cancellationToken: stoppingToken)
            .ConfigureAwait(false);

        await RabbitMqTopology
            .DeclareAsync(channel, options.Value.Exchange, stoppingToken)
            .ConfigureAwait(false);

        // Take a bounded number of unacknowledged messages at a time, so a restart
        // redelivers a small window rather than a whole queue.
        await channel.BasicQosAsync(0, prefetchCount: 10, global: false, stoppingToken)
            .ConfigureAwait(false);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => HandleDeliveryAsync(channel, delivery, stoppingToken);

        // autoAck false: the broker keeps the message until the work has committed.
        // With autoAck true a crash mid-handling would lose the payment entirely.
        await channel.BasicConsumeAsync(
            RabbitMqTopology.LedgerQueue,
            autoAck: false,
            consumer,
            stoppingToken).ConfigureAwait(false);

        logger.LogInformation("Ledger consumer listening on {Queue}.", RabbitMqTopology.LedgerQueue);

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
                await ApplyAsync(requested, cancellationToken).ConfigureAwait(false);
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
            // in the next step; until then a failed message is dropped rather than
            // spun forever in a redelivery loop.
            await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: false, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task ApplyAsync(PaymentRequested requested, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<RemitDbContext>();

        var payment = await context.Payments
            .FirstOrDefaultAsync(candidate => candidate.Id == requested.PaymentId, cancellationToken)
            .ConfigureAwait(false);

        if (payment is null)
        {
            logger.LogWarning("Payment {PaymentId} no longer exists; ignoring.", requested.PaymentId);
            return;
        }

        // Provisional duplicate guard: a payment that has already left Pending has
        // been handled. This is not sufficient on its own and is replaced by the
        // ProcessedMessage table in the next step, which makes the dedupe atomic
        // with the effect rather than a separate read.
        if (payment.Status != PaymentStatus.Pending)
        {
            logger.LogInformation(
                "Payment {PaymentId} is already {Status}; skipping duplicate delivery.",
                payment.Id,
                payment.Status);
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
            // Transfer produces the matched pair and touches both account rows, which
            // is what arms the optimistic concurrency check on the balance.
            var entries = Ledger.Transfer(payment.Id, source, destination, amount, now);

            context.LedgerEntries.AddRange(entries);
            payment.MarkSettled(now);

            logger.LogInformation("Payment {PaymentId} settled for {Amount}.", payment.Id, amount);
        }

        // One transaction: the ledger entries, the payment's new status, and the
        // outcome event that SaveChangesAsync writes to the outbox.
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
