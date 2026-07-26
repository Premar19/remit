using RabbitMQ.Client;
using Remit.Domain.Payments.Events;

namespace Remit.Infrastructure.Messaging;

public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string HostName { get; set; } = "localhost";

    public int Port { get; set; } = 5672;

    public string UserName { get; set; } = "guest";

    public string Password { get; set; } = "guest";

    public string Exchange { get; set; } = "remit.events";

    /// <summary>How often the relay looks for unpublished outbox rows.</summary>
    public TimeSpan RelayPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How many outbox rows the relay publishes per pass.</summary>
    public int RelayBatchSize { get; set; } = 50;
}

/// <summary>
/// The exchange, queues and bindings, declared in one place.
///
/// Every process declares the full topology on startup. Declarations are idempotent
/// in RabbitMQ, so whichever process starts first creates it and the others simply
/// agree. That matters because the broker may be restarted from empty at any point,
/// and no process should depend on another having gone first.
/// </summary>
public static class RabbitMqTopology
{
    /// <summary>Receives PaymentRequested and applies double-entry postings.</summary>
    public const string LedgerQueue = "remit.ledger";

    /// <summary>Receives PaymentReversed and posts compensating entries.</summary>
    public const string CompensationQueue = "remit.compensation";

    public static async Task DeclareAsync(IChannel channel, string exchange, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channel);

        // Topic exchange with the event's contract name as the routing key, so new
        // consumers can subscribe to new events without changing the publisher.
        await channel.ExchangeDeclareAsync(
            exchange,
            ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        await DeclareQueueAsync(channel, exchange, LedgerQueue,
            [nameof(PaymentRequested)], cancellationToken).ConfigureAwait(false);

        await DeclareQueueAsync(channel, exchange, CompensationQueue,
            [nameof(PaymentReversed)], cancellationToken).ConfigureAwait(false);

        // PaymentSettled and PaymentFailed are published to the exchange but no queue
        // binds them: they are already durable in the Payments table, and nothing
        // needs to react to them asynchronously. A topic exchange simply drops an
        // unroutable message, so declaring a queue nobody drains would only grow
        // without bound. A future status projector would add its own binding here.
    }

    private static async Task DeclareQueueAsync(
        IChannel channel,
        string exchange,
        string queue,
        string[] routingKeys,
        CancellationToken cancellationToken)
    {
        // Durable and non-auto-delete: the queue and its contents must survive a
        // broker restart, otherwise the outbox would be guaranteeing delivery to
        // something that forgets.
        await channel.QueueDeclareAsync(
            queue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        foreach (var routingKey in routingKeys)
        {
            await channel.QueueBindAsync(
                queue,
                exchange,
                routingKey,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
    }
}
