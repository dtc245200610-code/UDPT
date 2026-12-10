using BuildingBlocks.Messaging;
using MonitorWorker.Services;
using MonitorWorker.Workers;
using SensorData;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<RabbitMqOptions>(
    builder.Configuration.GetSection(RabbitMqOptions.SectionName));

builder.Services.AddIotDatabase(builder.Configuration);
builder.Services.AddSingleton<IRabbitMqConnectionManager, RabbitMqConnectionManager>();
builder.Services.AddScoped<IReadingProcessor, ReadingProcessor>();
builder.Services.AddHostedService<ReadingConsumerWorker>();

var host = builder.Build();
var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("MonitorWorker.Startup");
var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();

await host.Services.InitializeDatabaseWithRetryAsync(logger, lifetime.ApplicationStopping);
await host.RunAsync();
