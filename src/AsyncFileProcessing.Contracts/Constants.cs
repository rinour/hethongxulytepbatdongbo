namespace AsyncFileProcessing.Contracts;

public static class Constants
{
    public const string CorrelationIdHeader = "X-Correlation-ID";
    public const long DefaultMaxFileSizeBytes = 50L * 1024 * 1024; // 50 MB
}
