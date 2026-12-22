using AsyncFileProcessing.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace AsyncFileProcessing.Infrastructure.Storage;

public sealed class LocalFileStorage : IFileStorage
{
    private readonly string _rootPath;

    public LocalFileStorage(IOptions<StorageOptions> options)
    {
        _rootPath = Path.GetFullPath(options.Value.RootPath);
        Directory.CreateDirectory(Path.Combine(_rootPath, "uploads"));
        Directory.CreateDirectory(Path.Combine(_rootPath, "results"));
    }

    public async Task<string> SaveOriginalAsync(
        Guid fileId,
        string originalFileName,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        var safeName = SanitizeFileName(originalFileName);
        var relativePath = Path.Combine("uploads", $"{fileId:N}_{safeName}");
        var fullPath = ResolveFullPath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        await using var target = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await content.CopyToAsync(target, cancellationToken);
        return NormalizeRelativePath(relativePath);
    }

    public async Task<string> SaveResultAsync(
        Guid fileId,
        Guid jobId,
        string resultFileName,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        var safeName = SanitizeFileName(resultFileName);
        var relativePath = Path.Combine("results", $"{fileId:N}", $"{jobId:N}_{safeName}");
        var fullPath = ResolveFullPath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        await using var target = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await content.CopyToAsync(target, cancellationToken);
        return NormalizeRelativePath(relativePath);
    }

    public async Task<string> SaveResultBytesAsync(
        Guid fileId,
        Guid jobId,
        string resultFileName,
        byte[] data,
        CancellationToken cancellationToken = default)
    {
        await using var ms = new MemoryStream(data, writable: false);
        return await SaveResultAsync(fileId, jobId, resultFileName, ms, cancellationToken);
    }

    public Stream OpenRead(string relativePath)
    {
        var fullPath = ResolveFullPath(relativePath);
        return new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
    }

    public bool Exists(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var fullPath = ResolveFullPath(relativePath);
        return File.Exists(fullPath);
    }

    public string ResolveFullPath(string relativePath)
    {
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        var fullPath = Path.GetFullPath(Path.Combine(_rootPath, normalized));

        var rootWithSeparator = _rootPath.EndsWith(Path.DirectorySeparatorChar)
            ? _rootPath
            : _rootPath + Path.DirectorySeparatorChar;

        if (!fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"Invalid storage path outside root directory: {relativePath}");
        }

        return fullPath;
    }

    public static string SanitizeFileName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(name))
        {
            return "file.bin";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "file.bin" : cleaned;
    }

    private static string NormalizeRelativePath(string relativePath) => relativePath.Replace('\\', '/');
}
