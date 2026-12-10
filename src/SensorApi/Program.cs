using BuildingBlocks.Messaging;
using SensorApi.Endpoints;
using SensorApi.Messaging;
using SensorData;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));

builder.Services.AddIotDatabase(builder.Configuration);
builder.Services.AddSingleton<IRabbitMqConnectionManager, RabbitMqConnectionManager>();
builder.Services.AddSingleton<ISensorReadingPublisher, SensorReadingPublisher>();
builder.Services.AddHostedService<RabbitMqTopologyInitializer>();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader());
});

var app = builder.Build();

app.UseCors();

app.Use(async (context, next) =>
{
    var correlationId = context.Request.Headers.TryGetValue("X-Correlation-Id", out var headerValues)
        && !string.IsNullOrWhiteSpace(headerValues.FirstOrDefault())
        ? headerValues.First()!.Trim()
        : Guid.NewGuid().ToString("N")[..12];

    context.Items[SensorEndpoints.CorrelationIdItemKey] = correlationId;
    context.Response.Headers["X-Correlation-Id"] = correlationId;

    using (app.Logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId }))
    {
        await next();
    }
});

app.MapSensorEndpoints();

await app.Services.InitializeDatabaseWithRetryAsync(app.Logger, app.Lifetime.ApplicationStopping);

await app.RunAsync();
