namespace AsyncFileProcessing.Infrastructure.Storage;

public interface IFileStorage
{
    Task<string> SaveOriginalAsync(Guid fileId, string originalFileName, Stream content, CancellationToken cancellationToken = default);
    Task<string> SaveResultAsync(Guid fileId, Guid jobId, string resultFileName, Stream content, CancellationToken cancellationToken = default);
    Task<string> SaveResultBytesAsync(Guid fileId, Guid jobId, string resultFileName, byte[] data, CancellationToken cancellationToken = default);
    Stream OpenRead(string relativePath);
    bool Exists(string relativePath);
    string ResolveFullPath(string relativePath);
}
