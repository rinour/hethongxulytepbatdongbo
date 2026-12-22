using System.Security;
using System.Text;
using System.Text.Json;
using AsyncFileProcessing.Contracts;
using AsyncFileProcessing.Infrastructure.Entities;
using AsyncFileProcessing.Infrastructure.Storage;
using SkiaSharp;

namespace AsyncFileProcessing.Worker.Processors;

public sealed class ThumbnailFileProcessor(IFileStorage storage) : IFileProcessor
{
    public ProcessingOperation Operation => ProcessingOperation.Thumbnail;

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

        var targetWidth = Math.Clamp(options?.Width ?? 256, 32, 1024);
        var targetHeight = Math.Clamp(options?.Height ?? 256, 32, 1024);
        var baseName = Path.GetFileNameWithoutExtension(file.OriginalFileName);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = "file";
        }

        // Try generating a real resized PNG thumbnail if the uploaded file is a supported image.
        if (IsLikelyImage(file))
        {
            await using var sourceStream = storage.OpenRead(file.StoredPath);
            using var ms = new MemoryStream();
            await sourceStream.CopyToAsync(ms, cancellationToken);
            var sourceBytes = ms.ToArray();

            using var original = SKBitmap.Decode(sourceBytes);
            if (original is not null && original.Width > 0 && original.Height > 0)
            {
                var scale = Math.Min((double)targetWidth / original.Width, (double)targetHeight / original.Height);
                scale = Math.Min(scale, 1.0); // Do not upscale tiny images unnecessarily.
                var newWidth = Math.Max(1, (int)Math.Round(original.Width * scale));
                var newHeight = Math.Max(1, (int)Math.Round(original.Height * scale));

                var resizeInfo = new SKImageInfo(newWidth, newHeight, original.ColorType, original.AlphaType);
                using var resized = original.Resize(resizeInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
                                    ?? throw new InvalidOperationException("Failed to resize image thumbnail.");
                using var encoded = SKImage.FromBitmap(resized).Encode(SKEncodedImageFormat.Png, 90);
                var bytes = encoded.ToArray();

                var resultFileName = $"{baseName}_thumb_{newWidth}x{newHeight}.png";
                var storedPath = await storage.SaveResultBytesAsync(file.Id, job.Id, resultFileName, bytes, cancellationToken);

                var metadata = JsonSerializer.Serialize(new
                {
                    operation = "Thumbnail",
                    kind = "raster-png",
                    originalWidth = original.Width,
                    originalHeight = original.Height,
                    thumbnailWidth = newWidth,
                    thumbnailHeight = newHeight,
                    outputSizeBytes = bytes.Length
                });

                return new ProcessingResult(storedPath, resultFileName, "image/png", bytes.Length, metadata);
            }
        }

        // For non-image files (PDF, TXT, CSV, ZIP, etc.), generate a clean SVG thumbnail preview card.
        var svgBytes = GenerateSvgPreviewCard(file, targetWidth, targetHeight);
        var svgName = $"{baseName}_thumb.svg";
        var svgStoredPath = await storage.SaveResultBytesAsync(file.Id, job.Id, svgName, svgBytes, cancellationToken);

        var svgMetadata = JsonSerializer.Serialize(new
        {
            operation = "Thumbnail",
            kind = "svg-preview-card",
            thumbnailWidth = targetWidth,
            thumbnailHeight = targetHeight,
            outputSizeBytes = svgBytes.Length
        });

        return new ProcessingResult(svgStoredPath, svgName, "image/svg+xml", svgBytes.Length, svgMetadata);
    }

    private static bool IsLikelyImage(FileEntity file)
    {
        if (file.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var ext = Path.GetExtension(file.OriginalFileName).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp";
    }

    private static byte[] GenerateSvgPreviewCard(FileEntity file, int width, int height)
    {
        var ext = Path.GetExtension(file.OriginalFileName).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = "FILE";
        }

        var displayName = file.OriginalFileName.Length > 26
            ? string.Concat(file.OriginalFileName.AsSpan(0, 23), "...")
            : file.OriginalFileName;

        var escapedName = SecurityElement.Escape(displayName) ?? "file";
        var escapedExt = SecurityElement.Escape(ext) ?? "FILE";
        var sizeLabel = FormatBytes(file.SizeBytes);

        var svg = $"""
            <svg xmlns="http://www.w3.org/2000/svg" width="{width}" height="{height}" viewBox="0 0 256 256">
              <defs>
                <linearGradient id="bg" x1="0%" y1="0%" x2="100%" y2="100%">
                  <stop offset="0%" stop-color="#1e293b"/>
                  <stop offset="100%" stop-color="#0f172a"/>
                </linearGradient>
              </defs>
              <rect width="256" height="256" rx="20" fill="url(#bg)"/>
              <rect x="64" y="38" width="128" height="142" rx="12" fill="#334155" stroke="#60a5fa" stroke-width="2"/>
              <rect x="80" y="64" width="96" height="34" rx="8" fill="#2563eb"/>
              <text x="128" y="87" font-family="Segoe UI, Arial, sans-serif" font-size="18" font-weight="700" fill="#ffffff" text-anchor="middle">{escapedExt}</text>
              <rect x="80" y="114" width="96" height="8" rx="4" fill="#64748b"/>
              <rect x="80" y="130" width="76" height="8" rx="4" fill="#64748b"/>
              <rect x="80" y="146" width="84" height="8" rx="4" fill="#475569"/>
              <text x="128" y="206" font-family="Segoe UI, Arial, sans-serif" font-size="13" font-weight="600" fill="#f8fafc" text-anchor="middle">{escapedName}</text>
              <text x="128" y="226" font-family="Segoe UI, Arial, sans-serif" font-size="12" fill="#94a3b8" text-anchor="middle">{sizeLabel}</text>
            </svg>
            """;

        return Encoding.UTF8.GetBytes(svg);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }
}
