using AsyncFileProcessing.Infrastructure.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace AsyncFileProcessing.Infrastructure.Messaging;

public sealed class RabbitMqConnectionProvider(
    IOptions<RabbitMqOptions> options,
    ILogger<RabbitMqConnectionProvider> logger) : IAsyncDisposable
{
    private readonly RabbitMqOptions _options = options.Value;
    private readonly SemaphoreSlim _sync = new(1, 1);
    private IConnection? _connection;

    public bool IsConnected => _connection is { IsOpen: true };

    public async Task<IConnection> GetConnectionAsync(string clientProvidedName, CancellationToken cancellationToken = default)
    {
        if (_connection is { IsOpen: true })
        {
            return _connection;
        }

        await _sync.WaitAsync(cancellationToken);
        try
        {
            if (_connection is { IsOpen: true })
            {
                return _connection;
            }

            await DisposeConnectionUnsafeAsync();

            var factory = new ConnectionFactory
            {
                HostName = _options.HostName,
                Port = _options.Port,
                UserName = _options.UserName,
                Password = _options.Password,
                VirtualHost = _options.VirtualHost,
                AutomaticRecoveryEnabled = true,
                TopologyRecoveryEnabled = true,
                NetworkRecoveryInterval = TimeSpan.FromSeconds(5),
                RequestedHeartbeat = TimeSpan.FromSeconds(30)
            };

            _connection = await factory.CreateConnectionAsync(clientProvidedName, cancellationToken);
            _connection.ConnectionShutdownAsync += (_, args) =>
            {
                logger.LogWarning("RabbitMQ connection shutdown: {ReplyText} (Code={ReplyCode})", args.ReplyText, args.ReplyCode);
                return Task.CompletedTask;
            };
            _connection.RecoverySucceededAsync += (_, _) =>
            {
                logger.LogInformation("RabbitMQ connection recovered successfully.");
                return Task.CompletedTask;
            };

            logger.LogInformation(
                "Connected to RabbitMQ at {Host}:{Port} (vhost={VHost}) as {ClientName}.",
                _options.HostName,
                _options.Port,
                _options.VirtualHost,
                clientProvidedName);

            return _connection;
        }
        finally
        {
            _sync.Release();
        }
    }

    public async Task ResetAsync()
    {
        await _sync.WaitAsync();
        try
        {
            await DisposeConnectionUnsafeAsync();
        }
        finally
        {
            _sync.Release();
        }
    }

    private async Task DisposeConnectionUnsafeAsync()
    {
        if (_connection is not null)
        {
            try
            {
                await _connection.CloseAsync();
            }
            catch
            {
                // Ignore close failures during reconnect/shutdown.
            }

            await _connection.DisposeAsync();
            _connection = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ResetAsync();
        _sync.Dispose();
    }
}
