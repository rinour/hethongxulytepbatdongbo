using AsyncFileProcessing.Contracts;
using AsyncFileProcessing.Infrastructure.Entities;

namespace AsyncFileProcessing.Worker.Processors;

public sealed class NonRetryableProcessingException(string message, Exception? innerException = null)
    : Exception(message, innerException);

public interface IFileProcessor
{
    ProcessingOperation Operation { get; }
    Task<ProcessingResult> ProcessAsync(
        FileEntity file,
        JobEntity job,
        JobOptions? options,
        CancellationToken cancellationToken = default);
}
