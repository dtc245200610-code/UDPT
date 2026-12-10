namespace BuildingBlocks.Contracts;

public sealed record SensorReadingReceivedEvent(
    Guid ReadingId,
    string SensorId,
    string SensorName,
    string Unit,
    string Location,
    double Value,
    double AlertThreshold,
    DateTimeOffset MeasuredAt,
    DateTimeOffset ReceivedAt,
    string CorrelationId);

public sealed record SensorReadingProcessedEvent(
    Guid ReadingId,
    string SensorId,
    string SensorName,
    string Unit,
    string Location,
    double Value,
    double AlertThreshold,
    string AlertStatus,
    bool IsAlert,
    DateTimeOffset MeasuredAt,
    DateTimeOffset ProcessedAt,
    string CorrelationId);

public sealed record SensorAlertTriggeredEvent(
    Guid ReadingId,
    string SensorId,
    string SensorName,
    string Unit,
    string Location,
    double Value,
    double AlertThreshold,
    string AlertStatus,
    DateTimeOffset MeasuredAt,
    DateTimeOffset ProcessedAt,
    string CorrelationId,
    string Message);
