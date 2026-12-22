using System.IO.Compression;
using System.Text;
using System.Text.Json;
using AsyncFileProcessing.Contracts;
using AsyncFileProcessing.Infrastructure.Entities;
using AsyncFileProcessing.Infrastructure.Options;
using AsyncFileProcessing.Infrastructure.Storage;
using AsyncFileProcessing.Worker.Processors;
using Microsoft.Extensions.Options;
using SkiaSharp;
using Xunit;

namespace AsyncFileProcessing.Tests;

public sealed class ProcessorTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly LocalFileStorage _storage;

    public ProcessorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"fileproc-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _storage = new LocalFileStorage(Options.Create(new StorageOptions { RootPath = _tempRoot }));
    }

    [Fact]
    public async Task CompressFileProcessor_CreatesValidZipArchive()
    {
        var originalBytes = Encoding.UTF8.GetBytes("Hello distributed systems! " + new string('A', 200));
        var file = await SeedFileAsync("sample.txt", "text/plain", originalBytes);
        var job = new JobEntity { Id = Guid.NewGuid(), FileId = file.Id, Operation = ProcessingOperation.Compress };

        var processor = new CompressFileProcessor(_storage);
        var result = await processor.ProcessAsync(file, job, null);

        Assert.Equal("sample.zip", result.ResultFileName);
        Assert.Equal("application/zip", result.ContentType);
        Assert.True(_storage.Exists(result.StoredPath));

        await using var zipStream = _storage.OpenRead(result.StoredPath);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
        var entry = Assert.Single(archive.Entries);
        Assert.Equal("sample.txt", entry.Name);
        await using var entryStream = entry.Open();
        using var reader = new StreamReader(entryStream);
        Assert.Equal(Encoding.UTF8.GetString(originalBytes), await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task ThumbnailFileProcessor_ResizesRasterImageToPng()
    {
        using var bitmap = new SKBitmap(400, 200);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(59, 130, 246));
        }

        using var encoded = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
        var file = await SeedFileAsync("banner.png", "image/png", encoded.ToArray());
        var job = new JobEntity { Id = Guid.NewGuid(), FileId = file.Id, Operation = ProcessingOperation.Thumbnail };

        var processor = new ThumbnailFileProcessor(_storage);
        var result = await processor.ProcessAsync(file, job, new JobOptions(Width: 100, Height: 100));

        Assert.Equal("image/png", result.ContentType);
        Assert.True(_storage.Exists(result.StoredPath));

        await using var thumbStream = _storage.OpenRead(result.StoredPath);
        using var codec = SKCodec.Create(thumbStream);
        Assert.NotNull(codec);
        Assert.Equal(100, codec.Info.Width);
        Assert.Equal(50, codec.Info.Height);
    }

    [Fact]
    public async Task ThumbnailFileProcessor_GeneratesSvgPreviewForTextFile()
    {
        var file = await SeedFileAsync("report.pdf", "application/pdf", Encoding.UTF8.GetBytes("%PDF-1.4 fake"));
        var job = new JobEntity { Id = Guid.NewGuid(), FileId = file.Id, Operation = ProcessingOperation.Thumbnail };

        var processor = new ThumbnailFileProcessor(_storage);
        var result = await processor.ProcessAsync(file, job, new JobOptions(Width: 256, Height: 256));

        Assert.Equal("image/svg+xml", result.ContentType);
        Assert.EndsWith(".svg", result.ResultFileName);

        await using var stream = _storage.OpenRead(result.StoredPath);
        using var reader = new StreamReader(stream);
        var svg = await reader.ReadToEndAsync();
        Assert.Contains("<svg", svg);
        Assert.Contains("PDF", svg);
    }

    [Fact]
    public async Task TextConvertFileProcessor_ConvertsToUppercaseAndJson()
    {
        var file = await SeedFileAsync("notes.txt", "text/plain", Encoding.UTF8.GetBytes("line one\nline two"));
        var processor = new TextConvertFileProcessor(_storage);

        var upperJob = new JobEntity { Id = Guid.NewGuid(), FileId = file.Id, Operation = ProcessingOperation.Convert };
        var upperResult = await processor.ProcessAsync(file, upperJob, new JobOptions(Mode: "uppercase"));
        await using (var s = _storage.OpenRead(upperResult.StoredPath))
        using (var r = new StreamReader(s))
        {
            Assert.Equal("LINE ONE\nLINE TWO", await r.ReadToEndAsync());
        }

        var jsonJob = new JobEntity { Id = Guid.NewGuid(), FileId = file.Id, Operation = ProcessingOperation.Convert };
        var jsonResult = await processor.ProcessAsync(file, jsonJob, new JobOptions(Mode: "json"));
        Assert.Equal("application/json; charset=utf-8", jsonResult.ContentType);
        await using (var s = _storage.OpenRead(jsonResult.StoredPath))
        {
            using var doc = await JsonDocument.ParseAsync(s);
            Assert.Equal(2, doc.RootElement.GetProperty("lineCount").GetInt32());
        }
    }

    [Fact]
    public async Task TextConvertFileProcessor_RejectsBinaryFileAsNonRetryable()
    {
        var binaryBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x00, 0x0D, 0x0A, 0x1A };
        var file = await SeedFileAsync("binary.dat", "application/octet-stream", binaryBytes);
        var job = new JobEntity { Id = Guid.NewGuid(), FileId = file.Id, Operation = ProcessingOperation.Convert };

        var processor = new TextConvertFileProcessor(_storage);
        await Assert.ThrowsAsync<NonRetryableProcessingException>(() => processor.ProcessAsync(file, job, null));
    }

    [Fact]
    public async Task MetadataAnalyzeProcessor_ComputesHashesAndTextStats()
    {
        var content = "alpha beta\ngamma";
        var file = await SeedFileAsync("data.txt", "text/plain", Encoding.UTF8.GetBytes(content));
        var job = new JobEntity { Id = Guid.NewGuid(), FileId = file.Id, Operation = ProcessingOperation.Analyze };

        var processor = new MetadataAnalyzeProcessor(_storage);
        var result = await processor.ProcessAsync(file, job, null);

        Assert.Equal("data_analysis.json", result.ResultFileName);
        await using var stream = _storage.OpenRead(result.StoredPath);
        using var doc = await JsonDocument.ParseAsync(stream);
        Assert.Equal(64, doc.RootElement.GetProperty("sha256").GetString()!.Length);
        Assert.Equal(32, doc.RootElement.GetProperty("md5").GetString()!.Length);
        Assert.Equal(2, doc.RootElement.GetProperty("textStats").GetProperty("lineCount").GetInt32());
        Assert.Equal(3, doc.RootElement.GetProperty("textStats").GetProperty("wordCount").GetInt32());
    }

    [Fact]
    public void LocalFileStorage_BlocksPathTraversal()
    {
        Assert.Throws<UnauthorizedAccessException>(() => _storage.ResolveFullPath("../../etc/passwd"));
    }

    private async Task<FileEntity> SeedFileAsync(string name, string contentType, byte[] data)
    {
        var fileId = Guid.NewGuid();
        await using var ms = new MemoryStream(data);
        var storedPath = await _storage.SaveOriginalAsync(fileId, name, ms);
        return new FileEntity
        {
            Id = fileId,
            OriginalFileName = name,
            StoredPath = storedPath,
            ContentType = contentType,
            SizeBytes = data.LongLength,
            CorrelationId = Guid.NewGuid().ToString("N")
        };
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }
}
