namespace AsyncFileProcessing.Contracts;

public sealed record FileProcessingMessage(
    Guid JobId,
    Guid FileId,
    string Operation,
    string? OptionsJson,
    string CorrelationId,
    int RetryCount,
    DateTimeOffset CreatedAt);

public sealed record DeadLetterMessage(
    FileProcessingMessage OriginalMessage,
    string Reason,
    string? ErrorDetail,
    DateTimeOffset FailedAt,
    string WorkerInstance);
