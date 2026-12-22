namespace AsyncFileProcessing.Infrastructure.Entities;

public sealed class FileEntity
{
    public Guid Id { get; set; }
    public string OriginalFileName { get; set; } = string.Empty;
    public string StoredPath { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public string? Description { get; set; }
    public string CorrelationId { get; set; } = string.Empty;
    public DateTimeOffset UploadedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<JobEntity> Jobs { get; set; } = new List<JobEntity>();
}
