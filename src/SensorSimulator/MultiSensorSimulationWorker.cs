using System.Net;
using System.Net.Http.Json;
using System.Threading.Channels;
using BuildingBlocks.Contracts;
using Microsoft.Extensions.Options;

namespace SensorSimulator;

public sealed class MultiSensorSimulationWorker : BackgroundService
{
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SimulationOptions _options;
    private readonly ILogger<MultiSensorSimulationWorker> _logger;
    private readonly Channel<PendingReading> _retryBuffer;

    public MultiSensorSimulationWorker(
        IHttpClientFactory httpClientFactory,
        IOptions<SimulationOptions> options,
        ILogger<MultiSensorSimulationWorker> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;

        var capacity = Math.Max(50, _options.MaxBufferSize);
        _retryBuffer = Channel.CreateBounded<PendingReading>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_options.Sensors.Count == 0)
        {
            _logger.LogWarning("No sensors configured in Simulation:Sensors. Simulator exiting.");
            return;
        }

        _logger.LogInformation(
            "Starting IoT Sensor Simulator with {Count} sensors (Interval={IntervalMs}ms, AlertProbability={Prob:P0}).",
            _options.Sensors.Count,
            _options.IntervalMs,
            _options.AlertProbability);

        var sensorMap = _options.Sensors.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);

        // Register all configured sensors with retry until SensorApi is reachable.
        foreach (var sensor in _options.Sensors)
        {
            await EnsureSensorRegisteredWithRetryAsync(sensor, stoppingToken);
        }

        var tasks = _options.Sensors
            .Select((sensor, index) => SimulateSensorLoopAsync(sensor, index, stoppingToken))
            .ToList();

        tasks.Add(DrainRetryBufferAsync(sensorMap, stoppingToken));

        await Task.WhenAll(tasks);
    }

    private async Task SimulateSensorLoopAsync(
        SimulatedSensorConfig sensor,
        int sensorIndex,
        CancellationToken stoppingToken)
    {
        // Stagger initial sends slightly across sensors for readable logs.
        await Task.Delay(TimeSpan.FromMilliseconds(350 * sensorIndex), stoppingToken);

        var baseIntervalMs = Math.Clamp(_options.IntervalMs, 500, 60_000);

        while (!stoppingToken.IsCancellationRequested)
        {
            var value = GenerateValue(sensor);
            var reading = new PendingReading(
                SensorId: sensor.Id,
                Value: value,
                MeasuredAt: DateTimeOffset.UtcNow,
                CorrelationId: $"sim-{sensor.Id}-{Guid.NewGuid().ToString("N")[..8]}");

            var client = _httpClientFactory.CreateClient("SensorApi");
            var result = await TrySendReadingAsync(client, reading, stoppingToken);

            if (result == SendOutcome.SensorMissing)
            {
                await EnsureSensorRegisteredWithRetryAsync(sensor, stoppingToken);
                result = await TrySendReadingAsync(client, reading, stoppingToken);
            }

            if (result == SendOutcome.TransientFailure)
            {
                _retryBuffer.Writer.TryWrite(reading);
                _logger.LogWarning(
                    "[{SensorId}] Buffered reading {Value} {Unit} due to temporary API/Broker outage (CorrelationId={CorrelationId}).",
                    sensor.Id,
                    reading.Value,
                    sensor.Unit,
                    reading.CorrelationId);
            }
            else if (result == SendOutcome.Sent)
            {
                var marker = reading.Value > sensor.AlertThreshold ? "SPIKE" : "NORMAL";
                _logger.LogInformation(
                    "[{SensorId}] Sent {Marker} reading {Value} {Unit} (Threshold={Threshold}, CorrelationId={CorrelationId}).",
                    sensor.Id,
                    marker,
                    reading.Value,
                    sensor.Unit,
                    sensor.AlertThreshold,
                    reading.CorrelationId);
            }

            var jitterMs = Random.Shared.Next(-250, 251);
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(500, baseIntervalMs + jitterMs)), stoppingToken);
        }
    }

    private async Task DrainRetryBufferAsync(
        IReadOnlyDictionary<string, SimulatedSensorConfig> sensorMap,
        CancellationToken stoppingToken)
    {
        await foreach (var buffered in _retryBuffer.Reader.ReadAllAsync(stoppingToken))
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var client = _httpClientFactory.CreateClient("SensorApi");
                var outcome = await TrySendReadingAsync(client, buffered, stoppingToken);

                if (outcome == SendOutcome.SensorMissing && sensorMap.TryGetValue(buffered.SensorId, out var cfg))
                {
                    await EnsureSensorRegisteredWithRetryAsync(cfg, stoppingToken);
                    outcome = await TrySendReadingAsync(client, buffered, stoppingToken);
                }

                if (outcome == SendOutcome.Sent)
                {
                    _logger.LogInformation(
                        "[{SensorId}] Replayed buffered reading {Value} from {MeasuredAt:HH:mm:ss} (CorrelationId={CorrelationId}).",
                        buffered.SensorId,
                        buffered.Value,
                        buffered.MeasuredAt,
                        buffered.CorrelationId);
                    break;
                }

                if (outcome == SendOutcome.SensorMissing)
                {
                    break;
                }

                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private async Task EnsureSensorRegisteredWithRetryAsync(
        SimulatedSensorConfig sensor,
        CancellationToken stoppingToken)
    {
        var attempt = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            attempt++;
            try
            {
                var client = _httpClientFactory.CreateClient("SensorApi");
                var request = new CreateSensorRequest(
                    Id: sensor.Id,
                    Name: sensor.Name,
                    Type: sensor.Type,
                    Unit: sensor.Unit,
                    Location: sensor.Location,
                    AlertThreshold: sensor.AlertThreshold);

                using var response = await client.PostAsJsonAsync("/sensors", request, stoppingToken);
                if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.Conflict)
                {
                    _logger.LogInformation(
                        "Sensor '{SensorId}' ({Name}) ready in SensorApi (Status={StatusCode}).",
                        sensor.Id,
                        sensor.Name,
                        (int)response.StatusCode);
                    return;
                }

                _logger.LogWarning(
                    "Registering sensor '{SensorId}' returned HTTP {StatusCode}. Retrying...",
                    sensor.Id,
                    (int)response.StatusCode);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Unable to register sensor '{SensorId}' (attempt {Attempt}). Retrying in 3s...",
                    sensor.Id,
                    attempt);
            }

            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }

    private async Task<SendOutcome> TrySendReadingAsync(
        HttpClient client,
        PendingReading item,
        CancellationToken stoppingToken)
    {
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, $"/sensors/{Uri.EscapeDataString(item.SensorId)}/readings")
            {
                Content = JsonContent.Create(new SubmitReadingRequest(item.Value, item.MeasuredAt))
            };
            message.Headers.TryAddWithoutValidation("X-Correlation-Id", item.CorrelationId);

            using var response = await client.SendAsync(message, stoppingToken);
            if (response.IsSuccessStatusCode)
            {
                return SendOutcome.Sent;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return SendOutcome.SensorMissing;
            }

            _logger.LogWarning(
                "[{SensorId}] SensorApi returned HTTP {StatusCode} for reading (CorrelationId={CorrelationId}).",
                item.SensorId,
                (int)response.StatusCode,
                item.CorrelationId);
            return SendOutcome.TransientFailure;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                "[{SensorId}] Failed to reach SensorApi ({ErrorType}: {Message}).",
                item.SensorId,
                ex.GetType().Name,
                ex.Message);
            return SendOutcome.TransientFailure;
        }
    }

    private double GenerateValue(SimulatedSensorConfig sensor)
    {
        var triggerAlert = Random.Shared.NextDouble() < Math.Clamp(_options.AlertProbability, 0.0, 1.0);
        if (triggerAlert)
        {
            var minSpike = Math.Max(sensor.AlertThreshold + 0.5, sensor.MaxNormal);
            var maxSpike = Math.Max(minSpike + 1.0, sensor.MaxSpike);
            var spike = minSpike + Random.Shared.NextDouble() * (maxSpike - minSpike);
            return Math.Round(spike, 2);
        }

        var min = Math.Min(sensor.MinNormal, sensor.MaxNormal);
        var max = Math.Max(sensor.MinNormal, sensor.MaxNormal);
        var normal = min + Random.Shared.NextDouble() * (max - min);
        return Math.Round(normal, 2);
    }

    private sealed record PendingReading(
        string SensorId,
        double Value,
        DateTimeOffset MeasuredAt,
        string CorrelationId);

    private enum SendOutcome
    {
        Sent,
        SensorMissing,
        TransientFailure
    }
}
