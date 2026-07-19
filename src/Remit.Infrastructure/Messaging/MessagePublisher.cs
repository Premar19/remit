using System.Text;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Remit.Infrastructure.Messaging;

public interface IMessagePublisher
{
    /// <summary>
    /// Publishes and does not return until the broker has confirmed the message is
    /// safely stored. A caller that awaits this successfully may record the message
    /// as published.
    /// </summary>
    Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken);
}

internal sealed class RabbitMqPublisher(
    RabbitMqConnectionProvider connections,
    IOptions<RabbitMqOptions> options) : IMessagePublisher, IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IChannel? _channel;

    public async Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);

        var channel = await GetChannelAsync(cancellationToken).ConfigureAwait(false);

        var properties = new BasicProperties
        {
            // The consumer deduplicates on this. It is the domain event's id, carried
            // unchanged from the outbox row.
            MessageId = message.Id.ToString(),
            Type = message.Type,
            ContentType = "application/json",

            // Persistent, so the message survives a broker restart. A durable queue
            // holding transient messages would still lose them.
            Persistent = true,
        };

        await channel.BasicPublishAsync(
            exchange: options.Value.Exchange,
            routingKey: message.Type,
            mandatory: false,
            basicProperties: properties,
            body: new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(message.Payload)),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is { IsOpen: true })
        {
            return _channel;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (_channel is { IsOpen: true })
            {
                return _channel;
            }

            if (_channel is not null)
            {
                await _channel.DisposeAsync().ConfigureAwait(false);
                _channel = null;
            }

            var connection = await connections.GetConnectionAsync(cancellationToken).ConfigureAwait(false);

            // Publisher confirms turn BasicPublishAsync into a call that only
            // completes once the broker has taken responsibility for the message.
            // Without them, publishing is fire-and-forget and the relay would mark
            // messages published that the broker had in fact dropped.
            _channel = await connection.CreateChannelAsync(
                new CreateChannelOptions(
                    publisherConfirmationsEnabled: true,
                    publisherConfirmationTrackingEnabled: true),
                cancellationToken).ConfigureAwait(false);

            await RabbitMqTopology
                .DeclareAsync(_channel, options.Value.Exchange, cancellationToken)
                .ConfigureAwait(false);

            return _channel;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null)
        {
            await _channel.DisposeAsync().ConfigureAwait(false);
        }

        _gate.Dispose();
    }
}
