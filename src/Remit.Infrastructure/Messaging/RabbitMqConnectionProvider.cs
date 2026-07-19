using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace Remit.Infrastructure.Messaging;

/// <summary>
/// Owns the single long-lived connection to RabbitMQ and hands it out on demand.
///
/// The connection is created lazily rather than at startup. The broker being
/// unreachable must not stop the API from accepting payments: those payments still
/// land in the outbox, and the relay drains them once the broker returns. That is
/// precisely the outage this design is meant to survive.
/// </summary>
public sealed class RabbitMqConnectionProvider(
    IOptions<RabbitMqOptions> options,
    ILogger<RabbitMqConnectionProvider> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IConnection? _connection;

    public async Task<IConnection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        if (_connection is { IsOpen: true })
        {
            return _connection;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // Re-check: another caller may have connected while we waited.
            if (_connection is { IsOpen: true })
            {
                return _connection;
            }

            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
                _connection = null;
            }

            var settings = options.Value;

            var factory = new ConnectionFactory
            {
                HostName = settings.HostName,
                Port = settings.Port,
                UserName = settings.UserName,
                Password = settings.Password,

                // The client library transparently re-establishes the connection and
                // re-declares topology after a broker restart.
                AutomaticRecoveryEnabled = true,
                TopologyRecoveryEnabled = true,
                NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
            };

            _connection = await factory
                .CreateConnectionAsync(cancellationToken)
                .ConfigureAwait(false);

            logger.LogInformation(
                "Connected to RabbitMQ at {Host}:{Port}", settings.HostName, settings.Port);

            return _connection;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }

        _gate.Dispose();
    }
}
