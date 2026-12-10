using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using SensorData;

namespace MonitorWorker.Services;

public enum ReadingProcessOutcome
{
    Processed,
    DuplicateSkipped,
    InvalidSensor
}

public interface IReadingProcessor
{
    Task<ReadingProcessOutcome> ProcessAsync(SensorReadingReceivedEvent readingEvent, CancellationToken cancellationToken = default);
}

public sealed class ReadingProcessor : IReadingProcessor
{
    private readonly IotDbContext _db;
    private readonly IRabbitMqConnectionManager _connectionManager;
    private readonly ILogger<ReadingProcessor> _logger;

    public ReadingProcessor(
        IotDbContext db,
        IRabbitMqConnectionManager connectionManager,
        ILogger<ReadingProcessor> logger)
    {
        _db = db;
        _connectionManager = connectionManager;
        _logger = logger;
    }

    public async Task<ReadingProcessOutcome> ProcessAsync(
        SensorReadingReceivedEvent readingEvent,
        CancellationToken cancellationToken = default)
    {
        // Idempotent consumer check: skip readings that were already persisted.
        var exists = await _db.SensorReadings
            .AsNoTracking()
            .AnyAsync(r => r.Id == readingEvent.ReadingId, cancellationToken);

        if (exists)
        {
            _logger.LogInformation(
                "Skipping duplicate reading {ReadingId} for sensor {SensorId} (CorrelationId={CorrelationId}).",
                readingEvent.ReadingId,
                readingEvent.SensorId,
                readingEvent.CorrelationId);
            return ReadingProcessOutcome.DuplicateSkipped;
        }

        var sensor = await _db.Sensors
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == readingEvent.SensorId, cancellationToken);

        if (sensor is null)
        {
            _logger.LogWarning(
                "Sensor {SensorId} not found for reading {ReadingId} (CorrelationId={CorrelationId}). Sending to DLQ.",
                readingEvent.SensorId,
                readingEvent.ReadingId,
                readingEvent.CorrelationId);
            return ReadingProcessOutcome.InvalidSensor;
        }

        var (isAlert, alertStatus) = ThresholdEvaluator.Evaluate(readingEvent.Value, sensor.AlertThreshold);
        var measuredAtUtc = readingEvent.MeasuredAt.ToUniversalTime();
        var processedAtUtc = DateTimeOffset.UtcNow;

        var entity = new SensorReadingEntity
        {
            Id = readingEvent.ReadingId,
            SensorId = sensor.Id,
            MeasuredAt = measuredAtUtc,
            Value = readingEvent.Value,
            AlertThreshold = sensor.AlertThreshold,
            AlertStatus = alertStatus,
            IsAlert = isAlert,
            CorrelationId = readingEvent.CorrelationId,
            ProcessedAt = processedAtUtc
        };

        _db.SensorReadings.Add(entity);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            var persistedByRace = await _db.SensorReadings
                .AsNoTracking()
                .AnyAsync(r => r.Id == readingEvent.ReadingId, cancellationToken);

            if (persistedByRace)
            {
                _logger.LogInformation(
                    "Reading {ReadingId} already persisted concurrently. Treating as idempotent duplicate.",
                    readingEvent.ReadingId);
                return ReadingProcessOutcome.DuplicateSkipped;
            }

            throw;
        }

        _logger.LogInformation(
            "Saved reading {ReadingId} for sensor {SensorId}: Value={Value} {Unit}, Threshold={Threshold}, Status={AlertStatus} (CorrelationId={CorrelationId}).",
            entity.Id,
            sensor.Id,
            entity.Value,
            sensor.Unit,
            entity.AlertThreshold,
            entity.AlertStatus,
            entity.CorrelationId);

        var processedEvent = new SensorReadingProcessedEvent(
            ReadingId: entity.Id,
            SensorId: sensor.Id,
            SensorName: sensor.Name,
            Unit: sensor.Unit,
            Location: sensor.Location,
            Value: entity.Value,
            AlertThreshold: entity.AlertThreshold,
            AlertStatus: entity.AlertStatus,
            IsAlert: entity.IsAlert,
            MeasuredAt: entity.MeasuredAt,
            ProcessedAt: entity.ProcessedAt,
            CorrelationId: entity.CorrelationId);

        await _connectionManager.PublishJsonAsync(
            exchange: RabbitMqTopology.EventsExchange,
            routingKey: RabbitMqTopology.ReadingProcessedRoutingKey,
            payload: processedEvent,
            messageId: $"{entity.Id}:processed",
            correlationId: entity.CorrelationId,
            cancellationToken: cancellationToken);

        if (isAlert)
        {
            var alertMessage =
                $"Cảnh báo: {sensor.Name} ({sensor.Id}) tại {sensor.Location} đạt {entity.Value:0.##} {sensor.Unit} (vượt ngưỡng {entity.AlertThreshold:0.##} {sensor.Unit})";

            var alertEvent = new SensorAlertTriggeredEvent(
                ReadingId: entity.Id,
                SensorId: sensor.Id,
                SensorName: sensor.Name,
                Unit: sensor.Unit,
                Location: sensor.Location,
                Value: entity.Value,
                AlertThreshold: entity.AlertThreshold,
                AlertStatus: entity.AlertStatus,
                MeasuredAt: entity.MeasuredAt,
                ProcessedAt: entity.ProcessedAt,
                CorrelationId: entity.CorrelationId,
                Message: alertMessage);

            await _connectionManager.PublishJsonAsync(
                exchange: RabbitMqTopology.EventsExchange,
                routingKey: RabbitMqTopology.AlertTriggeredRoutingKey,
                payload: alertEvent,
                messageId: $"{entity.Id}:alert",
                correlationId: entity.CorrelationId,
                cancellationToken: cancellationToken);

            _logger.LogWarning(
                "ALERT TRIGGERED for sensor {SensorId}: {Value} > {Threshold} {Unit} (ReadingId={ReadingId}, CorrelationId={CorrelationId}).",
                sensor.Id,
                entity.Value,
                entity.AlertThreshold,
                sensor.Unit,
                entity.Id,
                entity.CorrelationId);
        }

        return ReadingProcessOutcome.Processed;
    }
}
