using System.Text;
using System.Text.Json;
using AsyncFileProcessing.Contracts;
using AsyncFileProcessing.Infrastructure.Messaging;
using AsyncFileProcessing.Infrastructure.Options;
using AsyncFileProcessing.Infrastructure.Persistence;
using AsyncFileProcessing.Worker.Processors;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace AsyncFileProcessing.Worker;

public sealed class WorkerStatusState
{
    public bool IsConnected { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? LastMessageAt { get; set; }
}

public sealed class FileProcessingWorker(
    IServiceScopeFactory scopeFactory,
    RabbitMqConnectionProvider connectionProvider,
    IEnumerable<IFileProcessor> processors,
    IOptions<RabbitMqOptions> options,
    WorkerStatusState statusState,
    ILogger<FileProcessingWorker> logger) : BackgroundService
{
    private readonly RabbitMqOptions _options = options.Value;
    private readonly Dictionary<ProcessingOperation, IFileProcessor> _processorMap =
        processors.ToDictionary(p => p.Operation);

    private readonly string _workerInstance = Environment.MachineName;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "FileProcessingWorker starting on instance {WorkerInstance} (Queue={QueueName}, Prefetch={Prefetch}, MaxRetries={MaxRetries}).",
            _workerInstance,
            _options.QueueName,
            _options.PrefetchCount,
            _options.MaxRetries);

        while (!stoppingToken.IsCancellationRequested)
        {
            IChannel? channel = null;
            try
            {
                var connection = await connectionProvider.GetConnectionAsync($"async-file-worker-{_workerInstance}", stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                await RabbitMqTopology.DeclareAsync(channel, _options, stoppingToken);
                await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: _options.PrefetchCount, global: false, cancellationToken: stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, eventArgs) =>
                {
                    await HandleDeliveryAsync(channel, eventArgs, stoppingToken);
                };

                var consumerTag = await channel.BasicConsumeAsync(
                    queue: _options.QueueName,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                statusState.IsConnected = true;
                statusState.LastError = null;

                logger.LogInformation("Worker subscribed to queue {QueueName} (consumerTag={ConsumerTag}).", _options.QueueName, consumerTag);

                var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                channel.ChannelShutdownAsync += (_, args) =>
                {
                    logger.LogWarning("Worker channel shutdown: {ReplyText} (Code={ReplyCode})", args.ReplyText, args.ReplyCode);
                    closedTcs.TrySetResult();
                    return Task.CompletedTask;
                };

                using var reg = stoppingToken.Register(() => closedTcs.TrySetResult());
                await closedTcs.Task;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                statusState.IsConnected = false;
                statusState.LastError = ex.Message;
                logger.LogWarning(ex, "Worker lost connection to RabbitMQ. Retrying in 5 seconds...");
                await connectionProvider.ResetAsync();
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
            finally
            {
                statusState.IsConnected = false;
                if (channel is not null)
                {
                    try
                    {
                        await channel.CloseAsync(cancellationToken: CancellationToken.None);
                    }
                    catch
                    {
                        // Ignore close errors.
                    }

                    await channel.DisposeAsync();
                }
            }
        }

        logger.LogInformation("FileProcessingWorker stopped.");
    }

    private async Task HandleDeliveryAsync(
        IChannel channel,
        BasicDeliverEventArgs eventArgs,
        CancellationToken stoppingToken)
    {
        statusState.LastMessageAt = DateTimeOffset.UtcNow;
        var rawBody = Encoding.UTF8.GetString(eventArgs.Body.Span);
        FileProcessingMessage? message;

        try
        {
            message = JsonSerializer.Deserialize<FileProcessingMessage>(rawBody);
            if (message is null || message.JobId == Guid.Empty)
            {
                throw new JsonException("Deserialized message is null or missing JobId.");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Invalid message payload received from queue. Sending directly to DLQ.");
            await channel.BasicNackAsync(eventArgs.DeliveryTag, multiple: false, requeue: false, cancellationToken: stoppingToken);
            return;
        }

        using var logScope = logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = message.CorrelationId,
            ["JobId"] = message.JobId,
            ["FileId"] = message.FileId,
            ["Operation"] = message.Operation,
            ["Attempt"] = message.RetryCount + 1
        });

        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var job = await db.Jobs
                .Include(j => j.File)
                .FirstOrDefaultAsync(j => j.Id == message.JobId, stoppingToken);

            if (job is null)
            {
                logger.LogWarning("Job {JobId} not found in database. Sending to DLQ.", message.JobId);
                await PublishDeadLetterAsync(channel, message, "JobNotFound", "Job record does not exist in database.", stoppingToken);
                await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                return;
            }

            // Idempotency guard: safely ACK duplicate messages for already completed jobs.
            if (job.Status == JobStatus.Completed)
            {
                logger.LogInformation("Job {JobId} is already Completed. Skipping duplicate delivery (idempotent ACK).", job.Id);
                await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                return;
            }

            if (job.File is null)
            {
                throw new NonRetryableProcessingException($"File '{job.FileId}' associated with job '{job.Id}' was not found.");
            }

            if (!_processorMap.TryGetValue(job.Operation, out var processor))
            {
                throw new NonRetryableProcessingException($"No processor registered for operation '{job.Operation}'.");
            }

            var now = DateTimeOffset.UtcNow;
            job.Status = JobStatus.Processing;
            job.AttemptCount = message.RetryCount + 1;
            job.StartedAt ??= now;
            job.ErrorMessage = null;
            job.UpdatedAt = now;
            await db.SaveChangesAsync(stoppingToken);

            logger.LogInformation(
                "Processing job {JobId} ({Operation}) for file '{FileName}' (attempt {Attempt}/{MaxRetries}).",
                job.Id,
                job.Operation,
                job.File.OriginalFileName,
                job.AttemptCount,
                job.MaxRetries);

            JobOptions? jobOptions = null;
            if (!string.IsNullOrWhiteSpace(job.OptionsJson))
            {
                jobOptions = JsonSerializer.Deserialize<JobOptions>(job.OptionsJson);
            }

            var result = await processor.ProcessAsync(job.File, job, jobOptions, stoppingToken);

            job.Status = JobStatus.Completed;
            job.ResultPath = result.StoredPath;
            job.ResultFileName = result.ResultFileName;
            job.ResultContentType = result.ContentType;
            job.ResultSizeBytes = result.SizeBytes;
            job.ResultMetadataJson = result.MetadataJson;
            job.ErrorMessage = null;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.UpdatedAt = job.CompletedAt.Value;
            await db.SaveChangesAsync(stoppingToken);

            logger.LogInformation(
                "Completed job {JobId} -> {ResultFileName} ({ResultSizeBytes} bytes).",
                job.Id,
                result.ResultFileName,
                result.SizeBytes);

            await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
        }
        catch (NonRetryableProcessingException ex)
        {
            logger.LogError(ex, "Non-retryable error for job {JobId}. Marking Failed and routing to DLQ.", message.JobId);
            await MarkJobFailedAsync(message.JobId, ex.Message, stoppingToken);
            await PublishDeadLetterAsync(channel, message, "NonRetryableError", ex.Message, stoppingToken);
            await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
        }
        catch (Exception ex)
        {
            var nextRetry = message.RetryCount + 1;
            if (nextRetry < _options.MaxRetries)
            {
                logger.LogWarning(
                    ex,
                    "Transient error for job {JobId} (attempt {Attempt}/{MaxRetries}). Routing to retry queue ({DelayMs}ms).",
                    message.JobId,
                    nextRetry,
                    _options.MaxRetries,
                    _options.RetryDelayMs);

                await MarkJobForRetryAsync(message.JobId, nextRetry, ex.Message, stoppingToken);
                await PublishRetryAsync(channel, message with { RetryCount = nextRetry }, stoppingToken);
                await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
            }
            else
            {
                logger.LogError(
                    ex,
                    "Job {JobId} exhausted all {MaxRetries} retries. Marking Failed and routing to DLQ.",
                    message.JobId,
                    _options.MaxRetries);

                await MarkJobFailedAsync(message.JobId, $"Exhausted {_options.MaxRetries} attempts: {ex.Message}", stoppingToken);
                await PublishDeadLetterAsync(channel, message with { RetryCount = nextRetry }, "RetriesExhausted", ex.Message, stoppingToken);
                await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
            }
        }
    }

    private async Task MarkJobForRetryAsync(Guid jobId, int attemptCount, string error, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return;

        job.Status = JobStatus.Pending;
        job.AttemptCount = attemptCount;
        job.ErrorMessage = $"Retry {attemptCount}/{_options.MaxRetries} scheduled: {Truncate(error, 1800)}";
        job.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    private async Task MarkJobFailedAsync(Guid jobId, string error, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return;

        job.Status = JobStatus.Failed;
        job.ErrorMessage = Truncate(error, 2000);
        job.CompletedAt = DateTimeOffset.UtcNow;
        job.UpdatedAt = job.CompletedAt.Value;
        await db.SaveChangesAsync(ct);
    }

    private async Task PublishRetryAsync(IChannel channel, FileProcessingMessage message, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
        var props = new BasicProperties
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
            exchange: _options.RetryExchangeName,
            routingKey: _options.RetryRoutingKey,
            mandatory: false,
            basicProperties: props,
            body: body,
            cancellationToken: ct);
    }

    private async Task PublishDeadLetterAsync(
        IChannel channel,
        FileProcessingMessage originalMessage,
        string reason,
        string? errorDetail,
        CancellationToken ct)
    {
        var dlqEnvelope = new DeadLetterMessage(
            originalMessage,
            reason,
            errorDetail,
            DateTimeOffset.UtcNow,
            _workerInstance);

        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(dlqEnvelope));
        var props = new BasicProperties
        {
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            MessageId = originalMessage.JobId.ToString(),
            CorrelationId = originalMessage.CorrelationId,
            Headers = new Dictionary<string, object?>
            {
                [AsyncFileProcessing.Contracts.Constants.CorrelationIdHeader] = originalMessage.CorrelationId,
                ["x-dead-letter-reason"] = reason
            }
        };

        await channel.BasicPublishAsync(
            exchange: _options.DeadLetterExchangeName,
            routingKey: _options.DeadLetterRoutingKey,
            mandatory: false,
            basicProperties: props,
            body: body,
            cancellationToken: ct);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
