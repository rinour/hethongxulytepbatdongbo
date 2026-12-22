using AsyncFileProcessing.Contracts;
using AsyncFileProcessing.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AsyncFileProcessing.Api.Services;

/// <summary>
/// Fault-tolerance helper: if RabbitMQ is temporarily unavailable when POST /jobs is called,
/// the job stays persisted as Pending (PublishedToQueue = false) and is automatically
/// republished once the broker recovers.
/// </summary>
public sealed class PendingJobOutboxService(
    IServiceScopeFactory scopeFactory,
    IJobPublisher publisher,
    ILogger<PendingJobOutboxService> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("PendingJobOutboxService started (poll interval: {Interval}s).", PollInterval.TotalSeconds);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(PollInterval, stoppingToken);
                await FlushPendingJobsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "PendingJobOutboxService cycle failed; will retry on next tick.");
            }
        }
    }

    private async Task FlushPendingJobsAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var unpublished = await db.Jobs
            .Where(j => !j.PublishedToQueue && j.Status == JobStatus.Pending)
            .OrderBy(j => j.CreatedAt)
            .Take(20)
            .ToListAsync(cancellationToken);

        if (unpublished.Count == 0)
        {
            return;
        }

        foreach (var job in unpublished)
        {
            var message = new FileProcessingMessage(
                job.Id,
                job.FileId,
                job.Operation.ToString(),
                job.OptionsJson,
                job.CorrelationId,
                job.AttemptCount,
                job.CreatedAt);

            try
            {
                await publisher.PublishAsync(message, cancellationToken);
                job.PublishedToQueue = true;
                job.ErrorMessage = null;
                job.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(cancellationToken);

                logger.LogInformation("Outbox republished pending job {JobId} successfully.", job.Id);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "RabbitMQ still unavailable while republishing job {JobId}.", job.Id);
                break; // Stop batch until broker is healthy again.
            }
        }
    }
}
