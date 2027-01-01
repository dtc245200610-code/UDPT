using AuditService.Services;
using AuditService.Workers;
using BuildingBlocks.Messaging;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));
builder.Services.Configure<AuditOptions>(
    builder.Configuration.GetSection(AuditOptions.SectionName));

builder.Services.AddSingleton(sp =>
{
    var opts = sp.GetRequiredService<IOptions<AuditOptions>>().Value;
    return new AuditTrailStore(opts.LogDirectory, opts.MaxInMemoryEntries);
});

builder.Services.AddSingleton<IRabbitMqConnectionManager, RabbitMqConnectionManager>();
builder.Services.AddHostedService<AuditConsumerWorker>();

var app = builder.Build();

app.MapGet("/health", (AuditTrailStore store, IRabbitMqConnectionManager rabbitMq) => Results.Ok(new
{
    service = "AuditService",
    status = rabbitMq.IsConnected ? "Healthy" : "Degraded",
    rabbitMq = rabbitMq.IsConnected ? "Connected" : "Reconnecting",
    totalAlertsRecorded = store.TotalRecorded,
    utcTime = DateTimeOffset.UtcNow
}));

app.MapGet("/audit/alerts", (int? limit, AuditTrailStore store, CancellationToken ct) =>
    store.GetRecentAlertsAsync(limit ?? 50, ct));

app.MapGet("/audit/summary", (AuditTrailStore store, CancellationToken ct) =>
    store.GetSummaryAsync(ct));

await app.RunAsync();
