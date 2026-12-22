using System.Text.Json;
using AsyncFileProcessing.Api.Middleware;
using AsyncFileProcessing.Api.Services;
using AsyncFileProcessing.Contracts;
using AsyncFileProcessing.Infrastructure.Entities;
using AsyncFileProcessing.Infrastructure.Messaging;
using AsyncFileProcessing.Infrastructure.Options;
using AsyncFileProcessing.Infrastructure.Persistence;
using AsyncFileProcessing.Infrastructure.Storage;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

if (builder.Configuration.GetValue<bool>("Logging:UseJson"))
{
    builder.Logging.ClearProviders();
    builder.Logging.AddJsonConsole(options =>
    {
        options.IncludeScopes = true;
        options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    });
}
else
{
    builder.Logging.AddSimpleConsole(options =>
    {
        options.IncludeScopes = true;
        options.SingleLine = true;
        options.TimestampFormat = "HH:mm:ss ";
    });
}

builder.Services.Configure<RabbitMqOptions>(builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));

var maxUploadSize = builder.Configuration.GetValue<long?>("Storage:MaxFileSizeBytes") ?? Constants.DefaultMaxFileSizeBytes;
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxUploadSize + 1024 * 1024);
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = maxUploadSize + 1024 * 1024);

builder.Services.AddAppDatabase(builder.Configuration);
builder.Services.AddSingleton<IFileStorage, LocalFileStorage>();
builder.Services.AddSingleton<RabbitMqConnectionProvider>();
builder.Services.AddSingleton<IJobPublisher, RabbitMqJobPublisher>();
builder.Services.AddHostedService<PendingJobOutboxService>();

builder.Services.AddOpenApi();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod());
});

var app = builder.Build();

app.UseCors();
app.UseMiddleware<CorrelationIdMiddleware>();

await app.Services.InitializeDatabaseAsync(app.Logger);

app.MapOpenApi();

app.MapGet("/", () => Results.Ok(new
{
    service = "AsyncFileProcessing.Api",
    status = "Running",
    endpoints = new[]
    {
        "POST /files",
        "GET /files",
        "GET /files/{id}",
        "GET /files/{id}/download",
        "GET /files/{id}/result",
        "POST /jobs",
        "GET /jobs",
        "GET /jobs/{id}",
        "GET /jobs/{id}/result",
        "POST /jobs/{id}/retry",
        "GET /stats",
        "GET /health/live",
        "GET /health/ready"
    }
}));

// Health checks
app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy", service = "file-api" }));

app.MapGet("/health/ready", async (AppDbContext db, IJobPublisher publisher, RabbitMqConnectionProvider mqProvider, CancellationToken ct) =>
{
    var dbOk = false;
    try
    {
        dbOk = await db.Database.CanConnectAsync(ct);
    }
    catch
    {
        dbOk = false;
    }

    var rabbitOk = publisher.IsConnected;
    if (!rabbitOk)
    {
        try
        {
            await mqProvider.GetConnectionAsync("async-file-processing-api-health", ct);
            rabbitOk = mqProvider.IsConnected;
        }
        catch
        {
            rabbitOk = false;
        }
    }

    var payload = new
    {
        status = dbOk && rabbitOk ? "Healthy" : "Degraded",
        database = dbOk ? "Up" : "Down",
        rabbitmq = rabbitOk ? "Up" : "Down"
    };

    return dbOk ? Results.Ok(payload) : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
});

// POST /files - Upload a file for processing
app.MapPost("/files", async (
    HttpRequest request,
    AppDbContext db,
    IFileStorage storage,
    IOptions<StorageOptions> storageOptions,
    ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    var logger = loggerFactory.CreateLogger("FilesEndpoint");
    var correlationId = GetCorrelationId(request.HttpContext);

    if (!request.HasFormContentType)
    {
        return Results.BadRequest(new { error = "Content-Type must be multipart/form-data with a 'file' field." });
    }

    var form = await request.ReadFormAsync(ct);
    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
    {
        return Results.BadRequest(new { error = "A non-empty file must be provided." });
    }

    if (file.Length > storageOptions.Value.MaxFileSizeBytes)
    {
        return Results.BadRequest(new
        {
            error = $"File size ({file.Length} bytes) exceeds max allowed size ({storageOptions.Value.MaxFileSizeBytes} bytes)."
        });
    }

    var description = form["description"].FirstOrDefault();
    var fileId = Guid.NewGuid();
    var contentType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType;

    await using var stream = file.OpenReadStream();
    var storedPath = await storage.SaveOriginalAsync(fileId, file.FileName, stream, ct);

    var entity = new FileEntity
    {
        Id = fileId,
        OriginalFileName = Path.GetFileName(file.FileName),
        StoredPath = storedPath,
        ContentType = contentType,
        SizeBytes = file.Length,
        Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim(),
        CorrelationId = correlationId,
        UploadedAt = DateTimeOffset.UtcNow
    };

    db.Files.Add(entity);
    await db.SaveChangesAsync(ct);

    logger.LogInformation(
        "Uploaded file {FileId} ({FileName}, {SizeBytes} bytes, CorrelationId={CorrelationId}).",
        entity.Id,
        entity.OriginalFileName,
        entity.SizeBytes,
        correlationId);

    var dto = new FileDto(
        entity.Id,
        entity.OriginalFileName,
        entity.ContentType,
        entity.SizeBytes,
        entity.Description,
        entity.CorrelationId,
        entity.UploadedAt,
        0,
        null);

    return Results.Created($"/files/{entity.Id}", dto);
}).DisableAntiforgery();

// GET /files - List uploaded files
app.MapGet("/files", async (AppDbContext db, CancellationToken ct) =>
{
    var files = await db.Files
        .AsNoTracking()
        .Include(f => f.Jobs)
        .OrderByDescending(f => f.UploadedAt)
        .ToListAsync(ct);

    var dtos = files.Select(f =>
    {
        var hasCompleted = f.Jobs.Any(j => j.Status == JobStatus.Completed && !string.IsNullOrEmpty(j.ResultPath));
        return new FileDto(
            f.Id,
            f.OriginalFileName,
            f.ContentType,
            f.SizeBytes,
            f.Description,
            f.CorrelationId,
            f.UploadedAt,
            f.Jobs.Count,
            hasCompleted ? $"/files/{f.Id}/result" : null);
    }).ToList();

    return Results.Ok(dtos);
});

// GET /files/{id} - Get file metadata and its jobs
app.MapGet("/files/{id:guid}", async (Guid id, AppDbContext db, CancellationToken ct) =>
{
    var file = await db.Files
        .AsNoTracking()
        .Include(f => f.Jobs)
        .FirstOrDefaultAsync(f => f.Id == id, ct);

    if (file is null)
    {
        return Results.NotFound(new { error = $"File '{id}' was not found." });
    }

    var jobs = file.Jobs
        .OrderByDescending(j => j.CreatedAt)
        .Select(j => MapJobDto(j, file.OriginalFileName))
        .ToList();

    return Results.Ok(new FileDetailDto(
        file.Id,
        file.OriginalFileName,
        file.ContentType,
        file.SizeBytes,
        file.Description,
        file.CorrelationId,
        file.UploadedAt,
        jobs));
});

// GET /files/{id}/download - Download original file
app.MapGet("/files/{id:guid}/download", async (Guid id, AppDbContext db, IFileStorage storage, CancellationToken ct) =>
{
    var file = await db.Files.AsNoTracking().FirstOrDefaultAsync(f => f.Id == id, ct);
    if (file is null)
    {
        return Results.NotFound(new { error = $"File '{id}' was not found." });
    }

    if (!storage.Exists(file.StoredPath))
    {
        return Results.NotFound(new { error = "Original file content is missing from storage." });
    }

    var stream = storage.OpenRead(file.StoredPath);
    return Results.File(stream, file.ContentType, file.OriginalFileName, enableRangeProcessing: true);
});

// GET /files/{id}/result - Download processed result file (latest completed job or specific ?jobId=)
app.MapGet("/files/{id:guid}/result", async (Guid id, Guid? jobId, AppDbContext db, IFileStorage storage, CancellationToken ct) =>
{
    var fileExists = await db.Files.AsNoTracking().AnyAsync(f => f.Id == id, ct);
    if (!fileExists)
    {
        return Results.NotFound(new { error = $"File '{id}' was not found." });
    }

    var query = db.Jobs.AsNoTracking().Where(j => j.FileId == id);
    if (jobId.HasValue)
    {
        query = query.Where(j => j.Id == jobId.Value);
    }
    else
    {
        query = query.Where(j => j.Status == JobStatus.Completed && j.ResultPath != null)
            .OrderByDescending(j => j.CompletedAt ?? j.UpdatedAt);
    }

    var job = await query.FirstOrDefaultAsync(ct);
    if (job is null)
    {
        return Results.NotFound(new { error = $"No completed processing result found for file '{id}'." });
    }

    if (job.Status != JobStatus.Completed || string.IsNullOrWhiteSpace(job.ResultPath))
    {
        return Results.Conflict(new
        {
            error = $"Job '{job.Id}' is not completed yet.",
            status = job.Status.ToString()
        });
    }

    if (!storage.Exists(job.ResultPath))
    {
        return Results.NotFound(new { error = "Result file is missing from storage." });
    }

    var stream = storage.OpenRead(job.ResultPath);
    return Results.File(
        stream,
        job.ResultContentType ?? "application/octet-stream",
        job.ResultFileName ?? $"result-{job.Id:N}.bin",
        enableRangeProcessing: true);
});

// POST /jobs - Create a processing job and enqueue to RabbitMQ
app.MapPost("/jobs", async (
    CreateJobRequest request,
    HttpContext httpContext,
    AppDbContext db,
    IJobPublisher publisher,
    IOptions<RabbitMqOptions> rabbitOptions,
    ILoggerFactory loggerFactory,
    CancellationToken ct) =>
{
    var logger = loggerFactory.CreateLogger("JobsEndpoint");
    var correlationId = GetCorrelationId(httpContext);

    if (request.FileId == Guid.Empty)
    {
        return Results.BadRequest(new { error = "fileId is required." });
    }

    if (!Enum.TryParse<ProcessingOperation>(request.Operation?.Trim(), ignoreCase: true, out var operation))
    {
        return Results.BadRequest(new
        {
            error = $"Unsupported operation '{request.Operation}'. Valid operations: {string.Join(", ", Enum.GetNames<ProcessingOperation>())}."
        });
    }

    var file = await db.Files.AsNoTracking().FirstOrDefaultAsync(f => f.Id == request.FileId, ct);
    if (file is null)
    {
        return Results.NotFound(new { error = $"File '{request.FileId}' was not found." });
    }

    var now = DateTimeOffset.UtcNow;
    var optionsJson = request.Options is null ? null : JsonSerializer.Serialize(request.Options);

    var job = new JobEntity
    {
        Id = Guid.NewGuid(),
        FileId = file.Id,
        Operation = operation,
        Status = JobStatus.Pending,
        OptionsJson = optionsJson,
        PublishedToQueue = false,
        AttemptCount = 0,
        MaxRetries = rabbitOptions.Value.MaxRetries,
        CorrelationId = correlationId,
        CreatedAt = now,
        UpdatedAt = now
    };

    db.Jobs.Add(job);
    await db.SaveChangesAsync(ct);

    var message = new FileProcessingMessage(
        job.Id,
        job.FileId,
        job.Operation.ToString(),
        job.OptionsJson,
        correlationId,
        0,
        job.CreatedAt);

    try
    {
        await publisher.PublishAsync(message, ct);
        job.PublishedToQueue = true;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Accepted($"/jobs/{job.Id}", MapJobDto(job, file.OriginalFileName));
    }
    catch (Exception ex)
    {
        logger.LogError(
            ex,
            "RabbitMQ publish failed for job {JobId}. Job remains Pending in DB and PendingJobOutboxService will republish it automatically.",
            job.Id);

        job.ErrorMessage = "Message broker temporarily unavailable. Queued for automatic republish.";
        job.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);

        return Results.Json(
            new
            {
                message = "Job saved as Pending, but RabbitMQ is temporarily unavailable. It will be published automatically when RabbitMQ recovers.",
                job = MapJobDto(job, file.OriginalFileName)
            },
            statusCode: StatusCodes.Status202Accepted);
    }
});

// GET /jobs - List jobs with optional filters
app.MapGet("/jobs", async (string? status, Guid? fileId, string? operation, int? limit, AppDbContext db, CancellationToken ct) =>
{
    var query = db.Jobs.AsNoTracking().Include(j => j.File).AsQueryable();

    if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<JobStatus>(status, ignoreCase: true, out var parsedStatus))
    {
        query = query.Where(j => j.Status == parsedStatus);
    }

    if (fileId.HasValue)
    {
        query = query.Where(j => j.FileId == fileId.Value);
    }

    if (!string.IsNullOrWhiteSpace(operation) && Enum.TryParse<ProcessingOperation>(operation, ignoreCase: true, out var parsedOp))
    {
        query = query.Where(j => j.Operation == parsedOp);
    }

    var take = Math.Clamp(limit ?? 100, 1, 500);
    var jobs = await query
        .OrderByDescending(j => j.CreatedAt)
        .Take(take)
        .ToListAsync(ct);

    return Results.Ok(jobs.Select(j => MapJobDto(j, j.File?.OriginalFileName ?? string.Empty)).ToList());
});

// GET /jobs/{id} - Get single job status & details
app.MapGet("/jobs/{id:guid}", async (Guid id, AppDbContext db, CancellationToken ct) =>
{
    var job = await db.Jobs
        .AsNoTracking()
        .Include(j => j.File)
        .FirstOrDefaultAsync(j => j.Id == id, ct);

    if (job is null)
    {
        return Results.NotFound(new { error = $"Job '{id}' was not found." });
    }

    return Results.Ok(MapJobDto(job, job.File?.OriginalFileName ?? string.Empty));
});

// GET /jobs/{id}/result - Download result file for a specific job
app.MapGet("/jobs/{id:guid}/result", async (Guid id, AppDbContext db, IFileStorage storage, CancellationToken ct) =>
{
    var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id, ct);
    if (job is null)
    {
        return Results.NotFound(new { error = $"Job '{id}' was not found." });
    }

    if (job.Status != JobStatus.Completed || string.IsNullOrWhiteSpace(job.ResultPath))
    {
        return Results.Conflict(new { error = $"Job '{id}' is not completed yet.", status = job.Status.ToString() });
    }

    if (!storage.Exists(job.ResultPath))
    {
        return Results.NotFound(new { error = "Result file is missing from storage." });
    }

    var stream = storage.OpenRead(job.ResultPath);
    return Results.File(
        stream,
        job.ResultContentType ?? "application/octet-stream",
        job.ResultFileName ?? $"result-{job.Id:N}.bin",
        enableRangeProcessing: true);
});

// POST /jobs/{id}/retry - Manually retry a Failed or unpublished job
app.MapPost("/jobs/{id:guid}/retry", async (
    Guid id,
    HttpContext httpContext,
    AppDbContext db,
    IJobPublisher publisher,
    CancellationToken ct) =>
{
    var job = await db.Jobs.Include(j => j.File).FirstOrDefaultAsync(j => j.Id == id, ct);
    if (job is null)
    {
        return Results.NotFound(new { error = $"Job '{id}' was not found." });
    }

    if (job.Status == JobStatus.Completed)
    {
        return Results.Conflict(new { error = "Completed jobs do not need to be retried." });
    }

    if (job.Status == JobStatus.Processing)
    {
        return Results.Conflict(new { error = "Job is currently being processed." });
    }

    var correlationId = GetCorrelationId(httpContext);
    job.Status = JobStatus.Pending;
    job.ErrorMessage = null;
    job.AttemptCount = 0;
    job.StartedAt = null;
    job.CompletedAt = null;
    job.PublishedToQueue = false;
    job.UpdatedAt = DateTimeOffset.UtcNow;
    await db.SaveChangesAsync(ct);

    var message = new FileProcessingMessage(
        job.Id,
        job.FileId,
        job.Operation.ToString(),
        job.OptionsJson,
        correlationId,
        0,
        job.CreatedAt);

    try
    {
        await publisher.PublishAsync(message, ct);
        job.PublishedToQueue = true;
        job.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
    catch
    {
        job.ErrorMessage = "Message broker temporarily unavailable. Queued for automatic republish.";
        await db.SaveChangesAsync(ct);
    }

    return Results.Accepted($"/jobs/{job.Id}", MapJobDto(job, job.File?.OriginalFileName ?? string.Empty));
});

// GET /stats - Quick summary statistics
app.MapGet("/stats", async (AppDbContext db, CancellationToken ct) =>
{
    var totalFiles = await db.Files.CountAsync(ct);
    var jobs = await db.Jobs.AsNoTracking().Select(j => new { j.Status, j.Operation, j.PublishedToQueue }).ToListAsync(ct);

    var byOperation = jobs
        .GroupBy(j => j.Operation.ToString())
        .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

    return Results.Ok(new StatsDto(
        totalFiles,
        jobs.Count,
        jobs.Count(j => j.Status == JobStatus.Pending),
        jobs.Count(j => j.Status == JobStatus.Processing),
        jobs.Count(j => j.Status == JobStatus.Completed),
        jobs.Count(j => j.Status == JobStatus.Failed),
        jobs.Count(j => !j.PublishedToQueue && j.Status == JobStatus.Pending),
        byOperation));
});

app.Run();

static string GetCorrelationId(HttpContext context) =>
    context.Items[Constants.CorrelationIdHeader]?.ToString() ?? Guid.NewGuid().ToString("N");

static JobDto MapJobDto(JobEntity job, string originalFileName)
{
    var resultUrl = job.Status == JobStatus.Completed && !string.IsNullOrWhiteSpace(job.ResultPath)
        ? $"/files/{job.FileId}/result?jobId={job.Id}"
        : null;

    return new JobDto(
        job.Id,
        job.FileId,
        originalFileName,
        job.Operation,
        job.Status,
        job.OptionsJson,
        job.PublishedToQueue,
        job.AttemptCount,
        job.MaxRetries,
        job.CorrelationId,
        job.ResultFileName,
        job.ResultContentType,
        job.ResultSizeBytes,
        resultUrl,
        job.ResultMetadataJson,
        job.ErrorMessage,
        job.CreatedAt,
        job.StartedAt,
        job.CompletedAt,
        job.UpdatedAt);
}

public partial class Program;
