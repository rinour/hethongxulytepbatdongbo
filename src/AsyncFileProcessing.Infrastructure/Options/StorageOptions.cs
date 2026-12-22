using AsyncFileProcessing.Contracts;

namespace AsyncFileProcessing.Infrastructure.Options;

public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    public string RootPath { get; set; } = "storage";
    public long MaxFileSizeBytes { get; set; } = Constants.DefaultMaxFileSizeBytes;
}
