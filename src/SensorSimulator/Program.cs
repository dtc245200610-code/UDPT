using SensorSimulator;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.Configure<SimulationOptions>(
    builder.Configuration.GetSection(SimulationOptions.SectionName));

var sensorApiBaseUrl = builder.Configuration["SensorApi:BaseUrl"];
if (string.IsNullOrWhiteSpace(sensorApiBaseUrl))
{
    throw new InvalidOperationException("Configuration 'SensorApi:BaseUrl' is required.");
}

builder.Services.AddHttpClient("SensorApi", client =>
{
    client.BaseAddress = new Uri(sensorApiBaseUrl.TrimEnd('/'));
    client.Timeout = TimeSpan.FromSeconds(5);
});

builder.Services.AddHostedService<MultiSensorSimulationWorker>();

var host = builder.Build();
await host.RunAsync();
