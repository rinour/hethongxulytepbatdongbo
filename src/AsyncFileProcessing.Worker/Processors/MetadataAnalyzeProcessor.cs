using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AsyncFileProcessing.Contracts;
using AsyncFileProcessing.Infrastructure.Entities;
using AsyncFileProcessing.Infrastructure.Storage;
using SkiaSharp;

namespace AsyncFileProcessing.Worker.Processors;

public sealed class MetadataAnalyzeProcessor(IFileStorage storage) : IFileProcessor
{
    public ProcessingOperation Operation => ProcessingOperation.Analyze;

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

        byte[] rawBytes;
        await using (var source = storage.OpenRead(file.StoredPath))
        await using (var ms = new MemoryStream())
        {
            await source.CopyToAsync(ms, cancellationToken);
            rawBytes = ms.ToArray();
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(rawBytes));
        var md5 = Convert.ToHexStringLower(MD5.HashData(rawBytes));

        int? lineCount = null;
        int? wordCount = null;
        int? charCount = null;
        int? imageWidth = null;
        int? imageHeight = null;

        if (!rawBytes.Take(Math.Min(rawBytes.Length, 4096)).Contains((byte)0))
        {
            var text = Encoding.UTF8.GetString(rawBytes);
            lineCount = text.Length == 0 ? 0 : text.Replace("\r\n", "\n").Split('\n').Length;
            wordCount = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            charCount = text.Length;
        }
        else
        {
            try
            {
                using var codec = SKCodec.Create(new MemoryStream(rawBytes));
                if (codec is not null)
                {
                    imageWidth = codec.Info.Width;
                    imageHeight = codec.Info.Height;
                }
            }
            catch
            {
                // Not a recognizable image format; leave dimensions null.
            }
        }

        var report = new
        {
            fileId = file.Id,
            originalFileName = file.OriginalFileName,
            contentType = file.ContentType,
            sizeBytes = rawBytes.LongLength,
            sha256,
            md5,
            textStats = lineCount.HasValue ? new { lineCount, wordCount, charCount } : null,
            imageStats = imageWidth.HasValue ? new { width = imageWidth, height = imageHeight } : null,
            analyzedAt = DateTimeOffset.UtcNow,
            workerInstance = Environment.MachineName
        };

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        var outputBytes = Encoding.UTF8.GetBytes(json);

        var baseName = Path.GetFileNameWithoutExtension(file.OriginalFileName);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "file";
        }

        var resultFileName = $"{baseName}_analysis.json";
        var storedPath = await storage.SaveResultBytesAsync(file.Id, job.Id, resultFileName, outputBytes, cancellationToken);

        var summaryMetadata = JsonSerializer.Serialize(new
        {
            operation = "Analyze",
            sha256,
            sizeBytes = rawBytes.LongLength,
            lineCount,
            wordCount,
            imageWidth,
            imageHeight
        });

        return new ProcessingResult(storedPath, resultFileName, "application/json; charset=utf-8", outputBytes.Length, summaryMetadata);
    }
}
