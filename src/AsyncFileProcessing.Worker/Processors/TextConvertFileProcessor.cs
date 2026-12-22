using System.Text;
using System.Text.Json;
using AsyncFileProcessing.Contracts;
using AsyncFileProcessing.Infrastructure.Entities;
using AsyncFileProcessing.Infrastructure.Storage;

namespace AsyncFileProcessing.Worker.Processors;

public sealed class TextConvertFileProcessor(IFileStorage storage) : IFileProcessor
{
    public ProcessingOperation Operation => ProcessingOperation.Convert;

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

        // Reject clearly binary files with a non-retryable error so DLQ behavior is easy to observe.
        if (LooksBinary(rawBytes))
        {
            throw new NonRetryableProcessingException(
                $"File '{file.OriginalFileName}' appears to be binary and cannot be converted as UTF-8 text.");
        }

        var text = Encoding.UTF8.GetString(rawBytes);
        var mode = (options?.Mode ?? "uppercase").Trim().ToLowerInvariant();
        var baseName = Path.GetFileNameWithoutExtension(file.OriginalFileName);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "converted";
        }

        string resultFileName;
        string contentType;
        byte[] outputBytes;

        switch (mode)
        {
            case "lowercase":
                outputBytes = Encoding.UTF8.GetBytes(text.ToLowerInvariant());
                resultFileName = $"{baseName}_lower.txt";
                contentType = "text/plain; charset=utf-8";
                break;

            case "json":
                var lines = text.Replace("\r\n", "\n").Split('\n');
                var jsonDoc = new
                {
                    fileName = file.OriginalFileName,
                    convertedAt = DateTimeOffset.UtcNow,
                    lineCount = lines.Length,
                    characterCount = text.Length,
                    lines
                };
                outputBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(jsonDoc, new JsonSerializerOptions { WriteIndented = true }));
                resultFileName = $"{baseName}_converted.json";
                contentType = "application/json; charset=utf-8";
                break;

            case "uppercase":
            default:
                mode = "uppercase";
                outputBytes = Encoding.UTF8.GetBytes(text.ToUpperInvariant());
                resultFileName = $"{baseName}_upper.txt";
                contentType = "text/plain; charset=utf-8";
                break;
        }

        var storedPath = await storage.SaveResultBytesAsync(file.Id, job.Id, resultFileName, outputBytes, cancellationToken);

        var metadata = JsonSerializer.Serialize(new
        {
            operation = "Convert",
            mode,
            inputSizeBytes = rawBytes.Length,
            outputSizeBytes = outputBytes.Length
        });

        return new ProcessingResult(storedPath, resultFileName, contentType, outputBytes.Length, metadata);
    }

    private static bool LooksBinary(byte[] bytes)
    {
        var sampleLength = Math.Min(bytes.Length, 4096);
        for (var i = 0; i < sampleLength; i++)
        {
            if (bytes[i] == 0)
            {
                return true;
            }
        }

        return false;
    }
}
