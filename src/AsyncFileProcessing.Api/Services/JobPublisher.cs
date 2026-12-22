using System.Text;
using System.Text.Json;
using AsyncFileProcessing.Contracts;
using AsyncFileProcessing.Infrastructure.Messaging;
using AsyncFileProcessing.Infrastructure.Options;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace AsyncFileProcessing.Api.Services;

public interface IJobPublisher
{
    Task PublishAsync(FileProcessingMessage message, CancellationToken cancellationToken = default);
    bool IsConnected { get; }
}

public sealed class RabbitMqJobPublisher(
    RabbitMqConnectionProvider connectionProvider,
    IOptions<RabbitMqOptions> options,
    ILogger<RabbitMqJobPublisher> logger) : IJobPublisher, IAsyncDisposable
{
    private readonly RabbitMqOptions _options = options.Value;
    private readonly SemaphoreSlim _sync = new(1, 1);
    private IChannel? _channel;
    private bool _topologyDeclared;

    public bool IsConnected => connectionProvider.IsConnected;

    public async Task PublishAsync(FileProcessingMessage message, CancellationToken cancellationToken = default)
    {
        await _sync.WaitAsync(cancellationToken);
        try
        {
            var channel = await EnsureChannelAsync(cancellationToken);
            var payload = JsonSerializer.Serialize(message);
            var body = Encoding.UTF8.GetBytes(payload);

            var properties = new BasicProperties
            {
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent,
                MessageId = message.JobId.ToString(),
                CorrelationId = message.CorrelationId,
                Headers = new Dictionary<string, object?>
                {
                    [AsyncFileProcessing.Contracts.Constants.CorrelationIdHeader] = message.CorrelationId,
                    ["x-retry-count"] = message.RetryCount
                }
            };

            await channel.BasicPublishAsync(
                exchange: _options.ExchangeName,
                routingKey: _options.RoutingKey,
                mandatory: true,
                basicProperties: properties,
                body: body,
                cancellationToken: cancellationToken);

            logger.LogInformation(
                "Published job {JobId} (File={FileId}, Operation={Operation}, Attempt={Attempt}, CorrelationId={CorrelationId}) to exchange {Exchange}/{RoutingKey}.",
                message.JobId,
                message.FileId,
                message.Operation,
                message.RetryCount + 1,
                message.CorrelationId,
                _options.ExchangeName,
                _options.RoutingKey);
        }
        catch
        {
            await ResetChannelUnsafeAsync();
            await connectionProvider.ResetAsync();
            throw;
        }
        finally
        {
            _sync.Release();
        }
    }

    private async Task<IChannel> EnsureChannelAsync(CancellationToken cancellationToken)
    {
        var connection = await connectionProvider.GetConnectionAsync("async-file-processing-api", cancellationToken);

        if (_channel is not { IsOpen: true })
        {
            var channelOptions = new CreateChannelOptions(
                publisherConfirmationsEnabled: true,
                publisherConfirmationTrackingEnabled: true);

            _channel = await connection.CreateChannelAsync(channelOptions, cancellationToken);
            _topologyDeclared = false;
        }

        if (!_topologyDeclared)
        {
            await RabbitMqTopology.DeclareAsync(_channel, _options, cancellationToken);
            _topologyDeclared = true;
        }

        return _channel;
    }

    private async Task ResetChannelUnsafeAsync()
    {
        if (_channel is not null)
        {
            try
            {
                await _channel.CloseAsync();
            }
            catch
            {
                // Ignore close failures during reset.
            }

            await _channel.DisposeAsync();
            _channel = null;
            _topologyDeclared = false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _sync.WaitAsync();
        try
        {
            await ResetChannelUnsafeAsync();
        }
        finally
        {
            _sync.Release();
            _sync.Dispose();
        }
    }
}
