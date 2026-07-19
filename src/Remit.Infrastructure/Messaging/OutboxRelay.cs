using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Remit.Infrastructure.Persistence;

namespace Remit.Infrastructure.Messaging;

/// <summary>
/// Moves committed outbox rows onto the broker.
///
/// This is the bridge between "durably recorded" and "actually delivered", and it is
/// deliberately the only thing that publishes. The API never talks to RabbitMQ, so
/// the broker being down cannot fail a request or lose an event.
/// </summary>
public sealed class OutboxRelay(
    IServiceScopeFactory scopeFactory,
    IMessagePublisher publisher,
    IOptions<RabbitMqOptions> options,
    TimeProvider timeProvider,
    ILogger<OutboxRelay> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Outbox relay started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var published = await PublishPendingAsync(stoppingToken).ConfigureAwait(false);

                // A full batch probably means more is waiting, so go straight round
                // again instead of sleeping through a backlog.
                if (published == options.Value.RelayBatchSize)
                {
                    continue;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // Never let a failure kill the loop. The broker being unreachable is
                // an expected condition, not a fatal one: the rows stay unpublished
                // and the next pass tries again.
                logger.LogWarning(exception, "Outbox relay pass failed; will retry.");
            }

            try
            {
                await Task.Delay(options.Value.RelayPollInterval, timeProvider, stoppingToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        logger.LogInformation("Outbox relay stopped.");
    }

    private async Task<int> PublishPendingAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<RemitDbContext>();

        // Oldest first, so events reach consumers in the order they occurred.
        //
        // This assumes a single relay instance. Running several would publish the
        // same rows twice; the fix is to claim a batch with
        // UPDATE ... WITH (UPDLOCK, READPAST), which is worth adding only once one
        // relay is actually the bottleneck.
        var pending = await context.OutboxMessages
            .Where(message => message.ProcessedAt == null)
            .OrderBy(message => message.OccurredAt)
            .Take(options.Value.RelayBatchSize)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (pending.Count == 0)
        {
            return 0;
        }

        var publishedCount = 0;

        foreach (var message in pending)
        {
            try
            {
                await publisher.PublishAsync(message, cancellationToken).ConfigureAwait(false);

                // Published first, marked second. A crash in this gap means the
                // message is published again on the next pass. That is at-least-once
                // delivery, and it is exactly why consumers must be idempotent.
                // The alternative ordering would risk losing messages entirely,
                // which is far worse than delivering one twice.
                message.MarkPublished(timeProvider.GetUtcNow());
                publishedCount++;
            }
            catch (Exception exception)
            {
                message.RecordFailure(exception.Message);

                logger.LogWarning(
                    exception,
                    "Failed to publish outbox message {MessageId} ({Type}); attempt {Attempts}.",
                    message.Id,
                    message.Type,
                    message.Attempts);

                // Stop the batch: if the broker is down the rest will fail too, and
                // ordering must not be broken by skipping ahead.
                break;
            }
        }

        // Saves both the successes and the recorded failure, so progress is never lost.
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (publishedCount > 0)
        {
            logger.LogInformation("Relayed {Count} outbox message(s).", publishedCount);
        }

        return publishedCount;
    }
}
