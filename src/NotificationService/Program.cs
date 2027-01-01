using BuildingBlocks.Messaging;
using NotificationService.Hubs;
using NotificationService.Workers;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));

builder.Services.AddSingleton<IRabbitMqConnectionManager, RabbitMqConnectionManager>();
builder.Services.AddSignalR();
builder.Services.AddHostedService<NotificationConsumerWorker>();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.SetIsOriginAllowed(_ => true)
            .AllowAnyMethod()
            .AllowAnyHeader()
            .AllowCredentials());
});

var app = builder.Build();

app.UseCors();

app.MapGet("/health", (IRabbitMqConnectionManager rabbitMq) => Results.Ok(new
{
    service = "NotificationService",
    status = rabbitMq.IsConnected ? "Healthy" : "Degraded",
    rabbitMq = rabbitMq.IsConnected ? "Connected" : "Reconnecting",
    hub = "/hubs/alerts",
    utcTime = DateTimeOffset.UtcNow
}));

app.MapHub<AlertHub>("/hubs/alerts");

await app.RunAsync();
