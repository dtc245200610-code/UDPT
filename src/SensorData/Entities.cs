namespace SensorData;

public sealed class SensorEntity
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "Generic";
    public string Unit { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public double AlertThreshold { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public List<SensorReadingEntity> Readings { get; set; } = [];
}

public sealed class SensorReadingEntity
{
    public Guid Id { get; set; }
    public string SensorId { get; set; } = string.Empty;
    public DateTimeOffset MeasuredAt { get; set; }
    public double Value { get; set; }
    public double AlertThreshold { get; set; }
    public string AlertStatus { get; set; } = string.Empty;
    public bool IsAlert { get; set; }
    public string CorrelationId { get; set; } = string.Empty;
    public DateTimeOffset ProcessedAt { get; set; }

    public SensorEntity? Sensor { get; set; }
}
