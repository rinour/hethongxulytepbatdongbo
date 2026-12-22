namespace AsyncFileProcessing.Contracts;

public sealed record FileDto(
    Guid Id,
    string OriginalFileName,
    string ContentType,
    long SizeBytes,
    string? Description,
    string CorrelationId,
    DateTimeOffset UploadedAt,
    int JobCount,
    string? LatestResultUrl);

public sealed record FileDetailDto(
    Guid Id,
    string OriginalFileName,
    string ContentType,
    long SizeBytes,
    string? Description,
    string CorrelationId,
    DateTimeOffset UploadedAt,
    IReadOnlyList<JobDto> Jobs);

public sealed record CreateJobRequest(
    Guid FileId,
    string Operation,
    JobOptions? Options = null);

public sealed record JobOptions(
    int? Width = null,
    int? Height = null,
    string? Mode = null);

public sealed record JobDto(
    Guid Id,
    Guid FileId,
    string OriginalFileName,
    ProcessingOperation Operation,
    JobStatus Status,
    string? OptionsJson,
    bool PublishedToQueue,
    int AttemptCount,
    int MaxRetries,
    string CorrelationId,
    string? ResultFileName,
    string? ResultContentType,
    long? ResultSizeBytes,
    string? ResultUrl,
    string? ResultMetadataJson,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset UpdatedAt);

public sealed record StatsDto(
    int TotalFiles,
    int TotalJobs,
    int PendingJobs,
    int ProcessingJobs,
    int CompletedJobs,
    int FailedJobs,
    int UnpublishedJobs,
    IReadOnlyDictionary<string, int> JobsByOperation);

public sealed record ProcessingResult(
    string StoredPath,
    string ResultFileName,
    string ContentType,
    long SizeBytes,
    string MetadataJson);
