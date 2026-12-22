using AsyncFileProcessing.Infrastructure.Messaging;
using AsyncFileProcessing.Infrastructure.Options;
using AsyncFileProcessing.Infrastructure.Persistence;
using AsyncFileProcessing.Infrastructure.Storage;
using AsyncFileProcessing.Worker;
using AsyncFileProcessing.Worker.Processors;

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

builder.Services.AddAppDatabase(builder.Configuration);
builder.Services.AddSingleton<IFileStorage, LocalFileStorage>();
builder.Services.AddSingleton<RabbitMqConnectionProvider>();
builder.Services.AddSingleton<WorkerStatusState>();

builder.Services.AddSingleton<IFileProcessor, CompressFileProcessor>();
builder.Services.AddSingleton<IFileProcessor, ThumbnailFileProcessor>();
builder.Services.AddSingleton<IFileProcessor, TextConvertFileProcessor>();
builder.Services.AddSingleton<IFileProcessor, MetadataAnalyzeProcessor>();

builder.Services.AddHostedService<FileProcessingWorker>();

var app = builder.Build();

await app.Services.InitializeDatabaseAsync(app.Logger);

app.MapGet("/health/live", () => Results.Ok(new
{
    status = "Healthy",
    service = "processing-worker",
    instance = Environment.MachineName
}));

app.MapGet("/health/ready", async (AppDbContext db, WorkerStatusState status, CancellationToken ct) =>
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

    var payload = new
    {
        status = dbOk && status.IsConnected ? "Healthy" : "Degraded",
        database = dbOk ? "Up" : "Down",
        rabbitmq = status.IsConnected ? "Up" : "Down",
        lastError = status.LastError,
        lastMessageAt = status.LastMessageAt,
        instance = Environment.MachineName
    };

    return dbOk && status.IsConnected
        ? Results.Ok(payload)
        : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.Run();
