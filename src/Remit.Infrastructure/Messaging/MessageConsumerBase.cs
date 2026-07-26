using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using Polly.Retry;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Remit.Application.Abstractions;
using Remit.Domain.Common;
using Remit.Infrastructure.Persistence;

namespace Remit.Infrastructure.Messaging;

/// <summary>
/// The shared machinery for a queue consumer: connect and reconnect, dispatch
/// deliveries concurrently, claim each message exactly once, retry contention with
/// backoff, and dead-letter what cannot be handled.
///
/// A subclass supplies only its queue, its name, and the effect to apply. Everything
/// that makes delivery safe lives here once, so the ledger and compensation consumers
/// cannot drift apart in how they handle duplicates or failures.
/// </summary>
public abstract class MessageConsumerBase(
    RabbitMqConnectionProvider connections,
    IServiceScopeFactory scopeFactory,
    IOptions<RabbitMqOptions> options,
    TimeProvider timeProvider,
    ILogger logger) : BackgroundService
{
    /// <summary>
    /// How many deliveries are handled at once.
    ///
    /// Greater than one deliberately. At one the consumer is single-threaded, two
    /// messages touching the same account can never collide, and the optimistic
    /// concurrency control would be dead code that still looks correct.
    /// </summary>
    private const ushort DispatchConcurrency = 5;

    /// <summary>
    /// Retries on a concurrency conflict, which is the expected, benign outcome of two
    /// transactions racing for the same account. Backoff with jitter spreads the
    /// retries out so contenders stop colliding in lock-step; ten attempts is far more
    /// than realistic contention needs, so exhausting it means something is genuinely
    /// wrong rather than merely busy.
    /// </summary>
    private const int MaxConcurrencyAttempts = 10;

    private readonly ResiliencePipeline _retryPipeline = new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            // Only concurrency conflicts are retried. A malformed message or a genuine
            // bug will not improve on a second attempt, so it falls straight through to
            // dead-lettering instead of wasting retries.
            ShouldHandle = new PredicateBuilder().Handle<ConcurrencyConflictException>(),
            MaxRetryAttempts = MaxConcurrencyAttempts,
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
            Delay = TimeSpan.FromMilliseconds(50),
            OnRetry = args =>
            {
                logger.LogInformation(
                    "Concurrency conflict; retry {Attempt} after {Delay}.",
                    args.AttemptNumber + 1,
                    args.RetryDelay);
                return default;
            },
        })
        .Build();

    protected abstract string QueueName { get; }

    protected abstract string ConsumerName { get; }

    /// <summary>
    /// Applies the effect of a delivered event to the given context.
    ///
    /// The implementation only mutates the context. The base has already claimed the
    /// message in the same context, and saves everything as one transaction once this
    /// returns, so the claim and the effect commit together or not at all.
    /// </summary>
    protected abstract Task ApplyAsync(
        IDomainEvent domainEvent,
        RemitDbContext context,
        CancellationToken cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("{Consumer} starting.", ConsumerName);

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
                logger.LogWarning(exception, "{Consumer} disconnected; reconnecting shortly.", ConsumerName);

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), timeProvider, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        logger.LogInformation("{Consumer} stopped.", ConsumerName);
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

        await RabbitMqTopology.DeclareAsync(channel, options.Value.Exchange, stoppingToken).ConfigureAwait(false);

        await channel.BasicQosAsync(0, prefetchCount: 10, global: false, stoppingToken).ConfigureAwait(false);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => HandleDeliveryAsync(channel, delivery, stoppingToken);

        // autoAck false: the broker keeps the message until the work has committed, so
        // a crash mid-handling redelivers rather than loses the message.
        await channel.BasicConsumeAsync(QueueName, autoAck: false, consumer, stoppingToken).ConfigureAwait(false);

        logger.LogInformation(
            "{Consumer} listening on {Queue} with dispatch concurrency {Concurrency}.",
            ConsumerName,
            QueueName,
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
        var typeName = delivery.BasicProperties.Type ?? string.Empty;
        var payload = Encoding.UTF8.GetString(delivery.Body.Span);

        IDomainEvent domainEvent;

        try
        {
            domainEvent = DomainEventContracts.Deserialize(typeName, payload);
        }
        catch (Exception exception)
        {
            // The message cannot even be parsed, so it can never succeed. Record it and
            // remove it from the queue rather than redelivering something poisonous.
            logger.LogError(exception, "{Consumer} could not deserialise a {Type} message.", ConsumerName, typeName);
            await DeadLetterAsync(ParseMessageId(delivery), typeName, payload, exception, attempts: 1, cancellationToken)
                .ConfigureAwait(false);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await _retryPipeline
                .ExecuteAsync(async token => await ClaimAndApplyAsync(domainEvent, token).ConfigureAwait(false), cancellationToken)
                .ConfigureAwait(false);

            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            // Either contention never resolved after every retry, or an unexpected
            // failure occurred. Dead-letter it so it is durably recorded and replayable,
            // then ack so one poisoned message cannot block the queue behind it. This is
            // the difference from silently dropping the message with a plain nack.
            var attempts = exception is ConcurrencyConflictException ? MaxConcurrencyAttempts + 1 : 1;

            logger.LogError(
                exception,
                "{Consumer} failed to handle message {EventId}; dead-lettering.",
                ConsumerName,
                domainEvent.EventId);

            await DeadLetterAsync(domainEvent.EventId, typeName, payload, exception, attempts, cancellationToken)
                .ConfigureAwait(false);

            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ClaimAndApplyAsync(IDomainEvent domainEvent, CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<RemitDbContext>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        // Claim the message before doing the work.
        //
        // This row is inserted in the same transaction as the effect below, so "this
        // message was handled by this consumer" and the handling itself commit together
        // or not at all. A duplicate delivery violates the (MessageId, ConsumerName)
        // primary key and the whole transaction is rejected, which is what makes
        // at-least-once delivery harmless.
        context.ProcessedMessages.Add(ProcessedMessage.Create(
            domainEvent.EventId,
            ConsumerName,
            timeProvider.GetUtcNow()));

        await ApplyAsync(domainEvent, context, cancellationToken).ConfigureAwait(false);

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DuplicateKeyException)
        {
            // The claim collided, so this message was already handled. Nothing to undo:
            // the transaction that would have repeated the effect was rejected whole.
            logger.LogInformation(
                "{Consumer} skipped already-handled message {EventId}.",
                ConsumerName,
                domainEvent.EventId);
        }
    }

    private async Task DeadLetterAsync(
        Guid messageId,
        string type,
        string payload,
        Exception exception,
        int attempts,
        CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<RemitDbContext>();

        context.DeadLetters.Add(DeadLetter.Create(
            messageId,
            type,
            payload,
            exception.Message,
            attempts,
            timeProvider.GetUtcNow()));

        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Guid ParseMessageId(BasicDeliverEventArgs delivery) =>
        Guid.TryParse(delivery.BasicProperties.MessageId, out var id) ? id : Guid.Empty;
}
