using System.IO.Compression;
using System.Text.Json;
using AsyncFileProcessing.Contracts;
using AsyncFileProcessing.Infrastructure.Entities;
using AsyncFileProcessing.Infrastructure.Storage;

namespace AsyncFileProcessing.Worker.Processors;

public sealed class CompressFileProcessor(IFileStorage storage) : IFileProcessor
{
    public ProcessingOperation Operation => ProcessingOperation.Compress;

    public async Task<ProcessingResult> ProcessAsync(
        FileEntity file,
        JobEntity job,
        JobOptions? options,
        CancellationToken cancellationToken = default)
    {
        if (!storage.Exists(file.StoredPath))
        {
            throw new FileNotFoundException($"Source file not found in storage: {file.StoredPath}");
        }

        var baseName = Path.GetFileNameWithoutExtension(file.OriginalFileName);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "archive";
        }

        var resultFileName = $"{baseName}.zip";

        await using var memoryStream = new MemoryStream();
        using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(file.OriginalFileName, CompressionLevel.Optimal);
            await using var entryStream = entry.Open();
            await using var sourceStream = storage.OpenRead(file.StoredPath);
            await sourceStream.CopyToAsync(entryStream, cancellationToken);
        }

        var compressedBytes = memoryStream.ToArray();
        var storedPath = await storage.SaveResultBytesAsync(file.Id, job.Id, resultFileName, compressedBytes, cancellationToken);

        var ratio = file.SizeBytes > 0
            ? Math.Round((1.0 - (double)compressedBytes.Length / file.SizeBytes) * 100, 2)
            : 0;

        var metadata = JsonSerializer.Serialize(new
        {
            operation = "Compress",
            originalSizeBytes = file.SizeBytes,
            compressedSizeBytes = compressedBytes.Length,
            compressionSavingsPercent = ratio,
            format = "zip"
        });

        return new ProcessingResult(storedPath, resultFileName, "application/zip", compressedBytes.Length, metadata);
    }
}
