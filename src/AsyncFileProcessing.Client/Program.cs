using System.Net.Http.Headers;
using AsyncFileProcessing.Contracts;

var builder = WebApplication.CreateBuilder(args);

var fileApiBaseUrl = (builder.Configuration["FileApi:BaseUrl"] ?? "http://localhost:5000").TrimEnd('/');

builder.Services.AddHttpClient("FileApi", client =>
{
    client.BaseAddress = new Uri(fileApiBaseUrl + "/");
    client.Timeout = TimeSpan.FromSeconds(120);
});

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new
{
    status = "Healthy",
    service = "web-client",
    fileApiBaseUrl
}));

app.MapGet("/api/health", async (IHttpClientFactory factory, CancellationToken ct) =>
{
    var client = factory.CreateClient("FileApi");
    try
    {
        using var response = await client.GetAsync("health/ready", ct);
        var content = await response.Content.ReadAsStringAsync(ct);
        return Results.Content(content, "application/json", statusCode: (int)response.StatusCode);
    }
    catch (Exception ex)
    {
        return Results.Json(new
        {
            status = "Unreachable",
            database = "Unknown",
            rabbitmq = "Unknown",
            error = ex.Message
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
});

app.MapGet("/api/stats", async (IHttpClientFactory factory, HttpContext ctx, CancellationToken ct) =>
    await ProxyJsonGetAsync(factory, "stats", ctx, ct));

app.MapGet("/api/files", async (IHttpClientFactory factory, HttpContext ctx, CancellationToken ct) =>
    await ProxyJsonGetAsync(factory, "files", ctx, ct));

app.MapGet("/api/files/{id:guid}", async (Guid id, IHttpClientFactory factory, HttpContext ctx, CancellationToken ct) =>
    await ProxyJsonGetAsync(factory, $"files/{id}", ctx, ct));

app.MapPost("/api/files", async (HttpContext ctx, IHttpClientFactory factory, CancellationToken ct) =>
{
    if (!ctx.Request.HasFormContentType)
    {
        return Results.BadRequest(new { error = "Expected multipart/form-data." });
    }

    var form = await ctx.Request.ReadFormAsync(ct);
    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
    if (file is null || file.Length == 0)
    {
        return Results.BadRequest(new { error = "Vui lòng chọn một tệp hợp lệ." });
    }

    using var content = new MultipartFormDataContent();
    await using var stream = file.OpenReadStream();
    var streamContent = new StreamContent(stream);
    streamContent.Headers.ContentType = new MediaTypeHeaderValue(
        string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType);
    content.Add(streamContent, "file", file.FileName);

    var description = form["description"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(description))
    {
        content.Add(new StringContent(description), "description");
    }

    var client = factory.CreateClient("FileApi");
    using var requestMessage = new HttpRequestMessage(HttpMethod.Post, "files") { Content = content };
    ForwardCorrelationId(ctx, requestMessage);

    using var response = await client.SendAsync(requestMessage, ct);
    CopyCorrelationId(response, ctx);
    var body = await response.Content.ReadAsStringAsync(ct);
    return Results.Content(body, response.Content.Headers.ContentType?.MediaType ?? "application/json", statusCode: (int)response.StatusCode);
}).DisableAntiforgery();

app.MapGet("/api/files/{id:guid}/download", async (Guid id, IHttpClientFactory factory, HttpContext ctx, CancellationToken ct) =>
    await ProxyFileDownloadAsync(factory, $"files/{id}/download", ctx, ct));

app.MapGet("/api/files/{id:guid}/result", async (Guid id, Guid? jobId, IHttpClientFactory factory, HttpContext ctx, CancellationToken ct) =>
{
    var path = jobId.HasValue ? $"files/{id}/result?jobId={jobId.Value}" : $"files/{id}/result";
    return await ProxyFileDownloadAsync(factory, path, ctx, ct);
});

app.MapGet("/api/jobs", async (HttpContext ctx, IHttpClientFactory factory, CancellationToken ct) =>
{
    var path = "jobs" + ctx.Request.QueryString.Value;
    return await ProxyJsonGetAsync(factory, path, ctx, ct);
});

app.MapGet("/api/jobs/{id:guid}", async (Guid id, IHttpClientFactory factory, HttpContext ctx, CancellationToken ct) =>
    await ProxyJsonGetAsync(factory, $"jobs/{id}", ctx, ct));

app.MapPost("/api/jobs", async (HttpContext ctx, IHttpClientFactory factory, CancellationToken ct) =>
{
    using var reader = new StreamReader(ctx.Request.Body);
    var jsonBody = await reader.ReadToEndAsync(ct);

    var client = factory.CreateClient("FileApi");
    using var requestMessage = new HttpRequestMessage(HttpMethod.Post, "jobs")
    {
        Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json")
    };
    ForwardCorrelationId(ctx, requestMessage);

    using var response = await client.SendAsync(requestMessage, ct);
    CopyCorrelationId(response, ctx);
    var body = await response.Content.ReadAsStringAsync(ct);
    return Results.Content(body, response.Content.Headers.ContentType?.MediaType ?? "application/json", statusCode: (int)response.StatusCode);
});

app.MapPost("/api/jobs/{id:guid}/retry", async (Guid id, HttpContext ctx, IHttpClientFactory factory, CancellationToken ct) =>
{
    var client = factory.CreateClient("FileApi");
    using var requestMessage = new HttpRequestMessage(HttpMethod.Post, $"jobs/{id}/retry");
    ForwardCorrelationId(ctx, requestMessage);

    using var response = await client.SendAsync(requestMessage, ct);
    CopyCorrelationId(response, ctx);
    var body = await response.Content.ReadAsStringAsync(ct);
    return Results.Content(body, response.Content.Headers.ContentType?.MediaType ?? "application/json", statusCode: (int)response.StatusCode);
});

app.Run();

static async Task<IResult> ProxyJsonGetAsync(IHttpClientFactory factory, string path, HttpContext ctx, CancellationToken ct)
{
    var client = factory.CreateClient("FileApi");
    try
    {
        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, path);
        ForwardCorrelationId(ctx, requestMessage);

        using var response = await client.SendAsync(requestMessage, ct);
        CopyCorrelationId(response, ctx);
        var body = await response.Content.ReadAsStringAsync(ct);
        return Results.Content(body, response.Content.Headers.ContentType?.MediaType ?? "application/json", statusCode: (int)response.StatusCode);
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = $"Không thể kết nối File API: {ex.Message}" }, statusCode: StatusCodes.Status502BadGateway);
    }
}

static async Task<IResult> ProxyFileDownloadAsync(IHttpClientFactory factory, string path, HttpContext ctx, CancellationToken ct)
{
    var client = factory.CreateClient("FileApi");
    try
    {
        using var requestMessage = new HttpRequestMessage(HttpMethod.Get, path);
        ForwardCorrelationId(ctx, requestMessage);

        var response = await client.SendAsync(requestMessage, HttpCompletionOption.ResponseHeadersRead, ct);
        CopyCorrelationId(response, ctx);

        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(ct);
            response.Dispose();
            return Results.Content(errBody, "application/json", statusCode: (int)response.StatusCode);
        }

        ctx.Response.StatusCode = (int)response.StatusCode;
        ctx.Response.ContentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        if (response.Content.Headers.ContentDisposition is not null)
        {
            ctx.Response.Headers.ContentDisposition = response.Content.Headers.ContentDisposition.ToString();
        }
        if (response.Content.Headers.ContentLength.HasValue)
        {
            ctx.Response.ContentLength = response.Content.Headers.ContentLength.Value;
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await stream.CopyToAsync(ctx.Response.Body, ct);
        response.Dispose();
        return Results.Empty;
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = $"Không thể tải tệp: {ex.Message}" }, statusCode: StatusCodes.Status502BadGateway);
    }
}

static void ForwardCorrelationId(HttpContext ctx, HttpRequestMessage request)
{
    var cid = ctx.Request.Headers[Constants.CorrelationIdHeader].FirstOrDefault()
              ?? Guid.NewGuid().ToString("N");
    request.Headers.TryAddWithoutValidation(Constants.CorrelationIdHeader, cid);
}

static void CopyCorrelationId(HttpResponseMessage response, HttpContext ctx)
{
    if (response.Headers.TryGetValues(Constants.CorrelationIdHeader, out var values))
    {
        var cid = values.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(cid))
        {
            ctx.Response.Headers[Constants.CorrelationIdHeader] = cid;
        }
    }
}
