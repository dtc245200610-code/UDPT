using System.Text.Json;
using BuildingBlocks.Contracts;

namespace AuditService.Services;

public sealed class AuditOptions
{
    public const string SectionName = "Audit";

    public string LogDirectory { get; set; } = "audit-logs";
    public int MaxInMemoryEntries { get; set; } = 200;
}

public sealed record AuditAlertEntry(
    Guid ReadingId,
    string SensorId,
    string SensorName,
    string Unit,
    string Location,
    double Value,
    double AlertThreshold,
    DateTimeOffset MeasuredAt,
    DateTimeOffset ProcessedAt,
    DateTimeOffset AuditedAt,
    string CorrelationId,
    string Message);

public sealed class AuditTrailStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly string _logFilePath;
    private readonly int _maxInMemoryEntries;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<Guid> _seenReadingIds = [];
    private readonly LinkedList<AuditAlertEntry> _recentEntries = new();
    private readonly Dictionary<string, SensorAlertStatsAccumulator> _bySensor = new(StringComparer.OrdinalIgnoreCase);

    private int _totalAlertsRecorded;
    private DateTimeOffset? _lastAlertAt;

    public AuditTrailStore(string logDirectory, int maxInMemoryEntries = 200)
    {
        Directory.CreateDirectory(logDirectory);
        _logFilePath = Path.Combine(logDirectory, "alerts.jsonl");
        _maxInMemoryEntries = Math.Max(10, maxInMemoryEntries);
        LoadExistingEntries();
    }

    public int TotalRecorded => _totalAlertsRecorded;

    public async Task<bool> RecordAlertAsync(
        SensorAlertTriggeredEvent alertEvent,
        CancellationToken cancellationToken = default)
    {
        var entry = new AuditAlertEntry(
            ReadingId: alertEvent.ReadingId,
            SensorId: alertEvent.SensorId,
            SensorName: alertEvent.SensorName,
            Unit: alertEvent.Unit,
            Location: alertEvent.Location,
            Value: alertEvent.Value,
            AlertThreshold: alertEvent.AlertThreshold,
            MeasuredAt: alertEvent.MeasuredAt.ToUniversalTime(),
            ProcessedAt: alertEvent.ProcessedAt.ToUniversalTime(),
            AuditedAt: DateTimeOffset.UtcNow,
            CorrelationId: alertEvent.CorrelationId,
            Message: alertEvent.Message);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_seenReadingIds.Add(entry.ReadingId))
            {
                return false;
            }

            var line = JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine;
            await File.AppendAllTextAsync(_logFilePath, line, cancellationToken);

            ApplyEntryInMemory(entry);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AuditAlertEntry>> GetRecentAlertsAsync(
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var effectiveLimit = Math.Clamp(limit, 1, _maxInMemoryEntries);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return _recentEntries.Take(effectiveLimit).ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AuditSummaryDto> GetSummaryAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var sensors = _bySensor.Values
                .OrderByDescending(s => s.AlertCount)
                .ThenBy(s => s.SensorId)
                .Select(s => new SensorAlertCountDto(
                    s.SensorId,
                    s.SensorName,
                    s.AlertCount,
                    s.LastValue,
                    s.LastThreshold,
                    s.LastAlertAt))
                .ToList();

            return new AuditSummaryDto(
                TotalAlertsRecorded: _totalAlertsRecorded,
                LastAlertAt: _lastAlertAt,
                AlertsBySensor: sensors);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void LoadExistingEntries()
    {
        if (!File.Exists(_logFilePath))
        {
            return;
        }

        foreach (var line in File.ReadLines(_logFilePath))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                var entry = JsonSerializer.Deserialize<AuditAlertEntry>(line, JsonOptions);
                if (entry is not null && _seenReadingIds.Add(entry.ReadingId))
                {
                    ApplyEntryInMemory(entry);
                }
            }
            catch (JsonException)
            {
                // Ignore corrupted/partial lines on recovery.
            }
        }
    }

    private void ApplyEntryInMemory(AuditAlertEntry entry)
    {
        _totalAlertsRecorded++;
        if (_lastAlertAt is null || entry.AuditedAt > _lastAlertAt)
        {
            _lastAlertAt = entry.AuditedAt;
        }

        _recentEntries.AddFirst(entry);
        while (_recentEntries.Count > _maxInMemoryEntries)
        {
            _recentEntries.RemoveLast();
        }

        if (!_bySensor.TryGetValue(entry.SensorId, out var acc))
        {
            acc = new SensorAlertStatsAccumulator(entry.SensorId, entry.SensorName);
            _bySensor[entry.SensorId] = acc;
        }

        acc.SensorName = entry.SensorName;
        acc.AlertCount++;
        acc.LastValue = entry.Value;
        acc.LastThreshold = entry.AlertThreshold;
        acc.LastAlertAt = entry.MeasuredAt;
    }

    public void Dispose() => _gate.Dispose();

    private sealed class SensorAlertStatsAccumulator
    {
        public SensorAlertStatsAccumulator(string sensorId, string sensorName)
        {
            SensorId = sensorId;
            SensorName = sensorName;
        }

        public string SensorId { get; }
        public string SensorName { get; set; }
        public int AlertCount { get; set; }
        public double LastValue { get; set; }
        public double LastThreshold { get; set; }
        public DateTimeOffset LastAlertAt { get; set; }
    }
}
