namespace BuildingBlocks.Contracts;

public static class AlertStatuses
{
    public const string Normal = "Normal";
    public const string Alert = "Alert";
}

public static class ThresholdEvaluator
{
    /// <summary>
    /// Evaluates whether a sensor reading exceeds the configured alert threshold.
    /// </summary>
    public static (bool IsAlert, string AlertStatus) Evaluate(double value, double alertThreshold)
    {
        var isAlert = value > alertThreshold;
        return (isAlert, isAlert ? AlertStatuses.Alert : AlertStatuses.Normal);
    }
}

public sealed record CreateSensorRequest(
    string? Id,
    string Name,
    string? Type,
    string? Unit,
    string? Location,
    double AlertThreshold);

public sealed record UpdateThresholdRequest(double AlertThreshold);

public sealed record SubmitReadingRequest(
    double Value,
    DateTimeOffset? MeasuredAt);

public sealed record SensorReadingDto(
    Guid ReadingId,
    string SensorId,
    string SensorName,
    string Unit,
    DateTimeOffset MeasuredAt,
    double Value,
    double AlertThreshold,
    string AlertStatus,
    bool IsAlert,
    string CorrelationId,
    DateTimeOffset ProcessedAt);

public sealed record SensorDto(
    string Id,
    string Name,
    string Type,
    string Unit,
    string Location,
    double AlertThreshold,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    SensorReadingDto? LatestReading);

public sealed record ReadingQueuedResponse(
    Guid ReadingId,
    string SensorId,
    double Value,
    double AlertThreshold,
    DateTimeOffset MeasuredAt,
    string Status,
    string CorrelationId);

public sealed record ReadingHistoryResponse(
    string SensorId,
    string SensorName,
    string Unit,
    DateTimeOffset? From,
    DateTimeOffset? To,
    int TotalCount,
    IReadOnlyList<SensorReadingDto> Readings);

public sealed record AlertNotificationDto(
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
