using System.Text.Json.Serialization;

namespace AsyncFileProcessing.Contracts;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum JobStatus
{
    Pending,
    Processing,
    Completed,
    Failed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ProcessingOperation
{
    Compress,
    Thumbnail,
    Convert,
    Analyze
}
