using AsyncFileProcessing.Contracts;

namespace AsyncFileProcessing.Infrastructure.Entities;

public sealed class JobEntity
{
    public Guid Id { get; set; }
    public Guid FileId { get; set; }
    public FileEntity? File { get; set; }

    public ProcessingOperation Operation { get; set; }
    public JobStatus Status { get; set; } = JobStatus.Pending;
    public string? OptionsJson { get; set; }

    public bool PublishedToQueue { get; set; }
    public int AttemptCount { get; set; }
    public int MaxRetries { get; set; } = 3;
    public string CorrelationId { get; set; } = string.Empty;

    public string? ResultPath { get; set; }
    public string? ResultFileName { get; set; }
    public string? ResultContentType { get; set; }
    public long? ResultSizeBytes { get; set; }
    public string? ResultMetadataJson { get; set; }
    public string? ErrorMessage { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
