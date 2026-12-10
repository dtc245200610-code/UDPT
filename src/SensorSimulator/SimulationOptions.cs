namespace SensorSimulator;

public sealed class SimulationOptions
{
    public const string SectionName = "Simulation";

    public int IntervalMs { get; set; } = 3000;
    public double AlertProbability { get; set; } = 0.25;
    public int MaxBufferSize { get; set; } = 500;
    public List<SimulatedSensorConfig> Sensors { get; set; } = [];
}

public sealed class SimulatedSensorConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = "Generic";
    public string Unit { get; set; } = "unit";
    public string Location { get; set; } = "Default";
    public double AlertThreshold { get; set; }
    public double MinNormal { get; set; }
    public double MaxNormal { get; set; }
    public double MaxSpike { get; set; }
}
