var builder = WebApplication.CreateBuilder(args);

var sensorApiBaseUrl = builder.Configuration["SensorApi:BaseUrl"];
if (string.IsNullOrWhiteSpace(sensorApiBaseUrl))
{
    throw new InvalidOperationException("Configuration 'SensorApi:BaseUrl' is required.");
}

var notificationServiceBaseUrl = builder.Configuration["NotificationService:BaseUrl"] ?? "http://localhost:5002";
var auditServiceBaseUrl = builder.Configuration["AuditService:BaseUrl"] ?? "http://localhost:5003";
var publicHubUrl = builder.Configuration["PublicConfig:NotificationHubUrl"] ?? "http://localhost:5002/hubs/alerts";

builder.Services.AddHttpClient("SensorApi", client =>
{
    client.BaseAddress = new Uri(sensorApiBaseUrl.TrimEnd('/'));
    client.Timeout = TimeSpan.FromSeconds(10);
});

builder.Services.AddHttpClient("NotificationService", client =>
{
    client.BaseAddress = new Uri(notificationServiceBaseUrl.TrimEnd('/'));
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddHttpClient("AuditService", client =>
{
    client.BaseAddress = new Uri(auditServiceBaseUrl.TrimEnd('/'));
    client.Timeout = TimeSpan.FromSeconds(5);
});

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", async (IHttpClientFactory httpClientFactory, CancellationToken ct) =>
{
    var sensorApiTask = ProbeHealthDetailsAsync(httpClientFactory, "SensorApi", ct);
    var notificationTask = ProbeHealthDetailsAsync(httpClientFactory, "NotificationService", ct);
    var auditTask = ProbeHealthDetailsAsync(httpClientFactory, "AuditService", ct);
    await Task.WhenAll(sensorApiTask, notificationTask, auditTask);

    return Results.Ok(new
    {
        service = "DashboardWeb",
        status = "Healthy",
        sensorApiReachable = sensorApiTask.Result.Reachable,
        notificationServiceReachable = notificationTask.Result.Reachable,
        auditServiceReachable = auditTask.Result.Reachable,
        utcTime = DateTimeOffset.UtcNow
    });
});

app.MapGet("/api/system-health", async (IHttpClientFactory httpClientFactory, CancellationToken ct) =>
{
    var sensorApiTask = ProbeHealthDetailsAsync(httpClientFactory, "SensorApi", ct);
    var notificationTask = ProbeHealthDetailsAsync(httpClientFactory, "NotificationService", ct);
    var auditTask = ProbeHealthDetailsAsync(httpClientFactory, "AuditService", ct);
    await Task.WhenAll(sensorApiTask, notificationTask, auditTask);

    return Results.Ok(new
    {
        dashboard = "Healthy",
        sensorApi = sensorApiTask.Result,
        notificationService = notificationTask.Result,
        auditService = auditTask.Result,
        checkedAt = DateTimeOffset.UtcNow
    });
});

app.MapGet("/api/config", () => Results.Ok(new
{
    notificationHubUrl = publicHubUrl
}));

app.MapGet("/api/sensors", (HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "SensorApi", "/sensors", ct));

app.MapPost("/api/sensors", (HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "SensorApi", "/sensors", ct));

app.MapPut("/api/sensors/{id}/threshold", (string id, HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "SensorApi", $"/sensors/{Uri.EscapeDataString(id)}/threshold", ct));

app.MapPost("/api/sensors/{id}/readings", (string id, HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "SensorApi", $"/sensors/{Uri.EscapeDataString(id)}/readings", ct));

app.MapGet("/api/sensors/{id}/readings/latest", (string id, HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "SensorApi", $"/sensors/{Uri.EscapeDataString(id)}/readings/latest", ct));

app.MapGet("/api/sensors/{id}/readings", (string id, HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "SensorApi", $"/sensors/{Uri.EscapeDataString(id)}/readings{ctx.Request.QueryString}", ct));

app.MapGet("/api/sensors/{id}/stats", (string id, HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "SensorApi", $"/sensors/{Uri.EscapeDataString(id)}/stats{ctx.Request.QueryString}", ct));

app.MapGet("/api/stats/overview", (HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "SensorApi", "/stats/overview", ct));

app.MapGet("/api/alerts", (HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "SensorApi", $"/alerts{ctx.Request.QueryString}", ct));

app.MapGet("/api/audit/summary", (HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "AuditService", "/audit/summary", ct));

app.MapGet("/api/audit/alerts", (HttpContext ctx, IHttpClientFactory f, CancellationToken ct) =>
    ForwardAsync(ctx, f, "AuditService", $"/audit/alerts{ctx.Request.QueryString}", ct));

await app.RunAsync();

static async Task<ServiceHealthSnapshot> ProbeHealthDetailsAsync(
    IHttpClientFactory httpClientFactory,
    string clientName,
    CancellationToken cancellationToken)
{
    try
    {
        var client = httpClientFactory.CreateClient(clientName);
        using var resp = await client.GetAsync("/health", cancellationToken);
        var json = await resp.Content.ReadAsStringAsync(cancellationToken);

        string? status = null;
        string? database = null;
        string? rabbitMq = null;

        if (!string.IsNullOrWhiteSpace(json))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("status", out var s)) status = s.GetString();
            if (root.TryGetProperty("database", out var d)) database = d.GetString();
            if (root.TryGetProperty("rabbitMq", out var r)) rabbitMq = r.GetString();
        }

        return new ServiceHealthSnapshot(
            Reachable: resp.IsSuccessStatusCode,
            Status: status ?? (resp.IsSuccessStatusCode ? "Healthy" : "Unavailable"),
            Database: database,
            RabbitMq: rabbitMq);
    }
    catch
    {
        return new ServiceHealthSnapshot(
            Reachable: false,
            Status: "Unavailable",
            Database: null,
            RabbitMq: null);
    }
}

static async Task<IResult> ForwardAsync(
    HttpContext context,
    IHttpClientFactory httpClientFactory,
    string clientName,
    string targetRelativeUrl,
    CancellationToken cancellationToken)
{
    var client = httpClientFactory.CreateClient(clientName);
    using var outgoing = new HttpRequestMessage(new HttpMethod(context.Request.Method), targetRelativeUrl);

    if (context.Request.Headers.TryGetValue("X-Correlation-Id", out var corrValues) &&
        !string.IsNullOrWhiteSpace(corrValues.FirstOrDefault()))
    {
        outgoing.Headers.TryAddWithoutValidation("X-Correlation-Id", corrValues.First()!);
    }

    if (HttpMethods.IsPost(context.Request.Method) || HttpMethods.IsPut(context.Request.Method))
    {
        using var reader = new StreamReader(context.Request.Body);
        var rawBody = await reader.ReadToEndAsync(cancellationToken);
        var mediaType = string.IsNullOrWhiteSpace(context.Request.ContentType)
            ? "application/json"
            : context.Request.ContentType.Split(';')[0].Trim();
        outgoing.Content = new StringContent(rawBody, System.Text.Encoding.UTF8, mediaType);
    }

    try
    {
        using var response = await client.SendAsync(outgoing, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/json; charset=utf-8";
        return Results.Content(body, contentType, statusCode: (int)response.StatusCode);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
        throw;
    }
    catch (Exception ex)
    {
        return Results.Json(
            new { error = $"{clientName} is temporarily unreachable.", detail = ex.Message },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}

sealed record ServiceHealthSnapshot(
    bool Reachable,
    string Status,
    string? Database,
    string? RabbitMq);
