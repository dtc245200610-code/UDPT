using System.Text.RegularExpressions;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.EntityFrameworkCore;
using SensorApi.Messaging;
using SensorData;

namespace SensorApi.Endpoints;

public static partial class SensorEndpoints
{
    public const string CorrelationIdItemKey = "CorrelationId";

    [GeneratedRegex("^[a-zA-Z0-9._-]{1,64}$")]
    private static partial Regex SensorIdPattern();

    public static IEndpointRouteBuilder MapSensorEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health", GetHealthAsync);
        app.MapPost("/sensors", CreateSensorAsync);
        app.MapPut("/sensors/{id}/threshold", UpdateThresholdAsync);
        app.MapGet("/sensors", GetSensorsAsync);
        app.MapPost("/sensors/{id}/readings", SubmitReadingAsync);
        app.MapGet("/sensors/{id}/readings/latest", GetLatestReadingAsync);
        app.MapGet("/sensors/{id}/readings", GetReadingHistoryAsync);
        app.MapGet("/sensors/{id}/stats", GetSensorStatsAsync);
        app.MapGet("/stats/overview", GetSystemOverviewStatsAsync);
        app.MapGet("/alerts", GetRecentAlertsAsync);

        return app;
    }

    public static async Task<IResult> GetHealthAsync(
        IotDbContext db,
        IRabbitMqConnectionManager rabbitMq,
        CancellationToken cancellationToken)
    {
        var dbHealthy = false;
        try
        {
            dbHealthy = await db.Database.CanConnectAsync(cancellationToken);
        }
        catch
        {
            dbHealthy = false;
        }

        var rabbitConnected = rabbitMq.IsConnected;
        var status = dbHealthy && rabbitConnected ? "Healthy" : "Degraded";

        var payload = new
        {
            service = "SensorApi",
            status,
            database = dbHealthy ? "Connected" : "Unavailable",
            rabbitMq = rabbitConnected ? "Connected" : "Reconnecting",
            utcTime = DateTimeOffset.UtcNow
        };

        return dbHealthy
            ? Results.Ok(payload)
            : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    public static async Task<IResult> CreateSensorAsync(
        CreateSensorRequest request,
        IotDbContext db,
        HttpContext httpContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("SensorApi.Endpoints");
        var correlationId = GetCorrelationId(httpContext);

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            return Results.BadRequest(new { error = "Sensor name is required." });
        }

        if (!double.IsFinite(request.AlertThreshold))
        {
            return Results.BadRequest(new { error = "AlertThreshold must be a finite number." });
        }

        var sensorId = string.IsNullOrWhiteSpace(request.Id)
            ? $"sensor-{Guid.NewGuid().ToString("N")[..8]}"
            : request.Id.Trim();

        if (!SensorIdPattern().IsMatch(sensorId))
        {
            return Results.BadRequest(new
            {
                error = "Sensor id may only contain letters, digits, '.', '_', '-', up to 64 characters."
            });
        }

        var exists = await db.Sensors.AsNoTracking().AnyAsync(s => s.Id == sensorId, cancellationToken);
        if (exists)
        {
            return Results.Conflict(new { error = $"Sensor '{sensorId}' already exists.", sensorId });
        }

        var now = DateTimeOffset.UtcNow;
        var entity = new SensorEntity
        {
            Id = sensorId,
            Name = request.Name.Trim(),
            Type = string.IsNullOrWhiteSpace(request.Type) ? "Generic" : request.Type.Trim(),
            Unit = string.IsNullOrWhiteSpace(request.Unit) ? "unit" : request.Unit.Trim(),
            Location = string.IsNullOrWhiteSpace(request.Location) ? "Unspecified" : request.Location.Trim(),
            AlertThreshold = request.AlertThreshold,
            CreatedAt = now,
            UpdatedAt = now
        };

        db.Sensors.Add(entity);
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Registered sensor {SensorId} ({Name}, Threshold={Threshold} {Unit}, CorrelationId={CorrelationId}).",
            entity.Id,
            entity.Name,
            entity.AlertThreshold,
            entity.Unit,
            correlationId);

        var dto = ToSensorDto(entity, latestReading: null);
        return Results.Created($"/sensors/{entity.Id}", dto);
    }

    public static async Task<IResult> UpdateThresholdAsync(
        string id,
        UpdateThresholdRequest request,
        IotDbContext db,
        HttpContext httpContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("SensorApi.Endpoints");
        var correlationId = GetCorrelationId(httpContext);

        if (!double.IsFinite(request.AlertThreshold))
        {
            return Results.BadRequest(new { error = "AlertThreshold must be a finite number." });
        }

        var sensor = await db.Sensors.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (sensor is null)
        {
            return Results.NotFound(new { error = $"Sensor '{id}' was not found." });
        }

        sensor.AlertThreshold = request.AlertThreshold;
        sensor.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Updated threshold for sensor {SensorId} to {Threshold} (CorrelationId={CorrelationId}).",
            sensor.Id,
            sensor.AlertThreshold,
            correlationId);

        var latest = await db.SensorReadings
            .AsNoTracking()
            .Where(r => r.SensorId == sensor.Id)
            .OrderByDescending(r => r.MeasuredAt)
            .ThenByDescending(r => r.ProcessedAt)
            .FirstOrDefaultAsync(cancellationToken);

        return Results.Ok(ToSensorDto(sensor, latest is null ? null : ToReadingDto(latest, sensor)));
    }

    public static async Task<IResult> GetSensorsAsync(
        IotDbContext db,
        CancellationToken cancellationToken)
    {
        var rows = await db.Sensors
            .AsNoTracking()
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.Id)
            .Select(s => new
            {
                Sensor = s,
                Latest = s.Readings
                    .OrderByDescending(r => r.MeasuredAt)
                    .ThenByDescending(r => r.ProcessedAt)
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        var result = rows
            .Select(row => ToSensorDto(
                row.Sensor,
                row.Latest is null ? null : ToReadingDto(row.Latest, row.Sensor)))
            .ToList();

        return Results.Ok(result);
    }

    public static async Task<IResult> SubmitReadingAsync(
        string id,
        SubmitReadingRequest request,
        IotDbContext db,
        ISensorReadingPublisher publisher,
        HttpContext httpContext,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("SensorApi.Endpoints");
        var correlationId = GetCorrelationId(httpContext);

        if (!double.IsFinite(request.Value))
        {
            return Results.BadRequest(new { error = "Reading value must be a finite number." });
        }

        var sensor = await db.Sensors
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (sensor is null)
        {
            return Results.NotFound(new { error = $"Sensor '{id}' was not found." });
        }

        var readingId = Guid.NewGuid();
        var measuredAt = (request.MeasuredAt ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var receivedAt = DateTimeOffset.UtcNow;

        var integrationEvent = new SensorReadingReceivedEvent(
            ReadingId: readingId,
            SensorId: sensor.Id,
            SensorName: sensor.Name,
            Unit: sensor.Unit,
            Location: sensor.Location,
            Value: request.Value,
            AlertThreshold: sensor.AlertThreshold,
            MeasuredAt: measuredAt,
            ReceivedAt: receivedAt,
            CorrelationId: correlationId);

        try
        {
            await publisher.PublishReadingReceivedAsync(integrationEvent, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to queue reading {ReadingId} for sensor {SensorId} (CorrelationId={CorrelationId}) because RabbitMQ is unavailable.",
                readingId,
                sensor.Id,
                correlationId);

            return Results.Json(
                new
                {
                    error = "Message broker is temporarily unavailable. Please retry.",
                    sensorId = sensor.Id,
                    correlationId
                },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        var response = new ReadingQueuedResponse(
            ReadingId: readingId,
            SensorId: sensor.Id,
            Value: request.Value,
            AlertThreshold: sensor.AlertThreshold,
            MeasuredAt: measuredAt,
            Status: "Queued",
            CorrelationId: correlationId);

        return Results.Accepted($"/sensors/{sensor.Id}/readings/latest", response);
    }

    public static async Task<IResult> GetLatestReadingAsync(
        string id,
        IotDbContext db,
        CancellationToken cancellationToken)
    {
        var sensor = await db.Sensors
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (sensor is null)
        {
            return Results.NotFound(new { error = $"Sensor '{id}' was not found." });
        }

        var latest = await db.SensorReadings
            .AsNoTracking()
            .Where(r => r.SensorId == id)
            .OrderByDescending(r => r.MeasuredAt)
            .ThenByDescending(r => r.ProcessedAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (latest is null)
        {
            return Results.NotFound(new { error = $"No readings recorded yet for sensor '{id}'." });
        }

        return Results.Ok(ToReadingDto(latest, sensor));
    }

    public static async Task<IResult> GetReadingHistoryAsync(
        string id,
        DateTimeOffset? from,
        DateTimeOffset? to,
        string? status,
        int? limit,
        IotDbContext db,
        CancellationToken cancellationToken)
    {
        var sensor = await db.Sensors
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (sensor is null)
        {
            return Results.NotFound(new { error = $"Sensor '{id}' was not found." });
        }

        var fromUtc = from?.ToUniversalTime();
        var toUtc = to?.ToUniversalTime();

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
        {
            return Results.BadRequest(new { error = "'from' timestamp must be earlier than or equal to 'to'." });
        }

        bool? filterAlert = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (status.Equals(AlertStatuses.Alert, StringComparison.OrdinalIgnoreCase))
            {
                filterAlert = true;
            }
            else if (status.Equals(AlertStatuses.Normal, StringComparison.OrdinalIgnoreCase))
            {
                filterAlert = false;
            }
            else
            {
                return Results.BadRequest(new { error = "Status filter must be 'Normal' or 'Alert'." });
            }
        }

        var effectiveLimit = Math.Clamp(limit ?? 100, 1, 1000);

        var query = db.SensorReadings
            .AsNoTracking()
            .Where(r => r.SensorId == id);

        if (fromUtc.HasValue)
        {
            query = query.Where(r => r.MeasuredAt >= fromUtc.Value);
        }

        if (toUtc.HasValue)
        {
            query = query.Where(r => r.MeasuredAt <= toUtc.Value);
        }

        if (filterAlert.HasValue)
        {
            query = query.Where(r => r.IsAlert == filterAlert.Value);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        var entities = await query
            .OrderByDescending(r => r.MeasuredAt)
            .ThenByDescending(r => r.ProcessedAt)
            .Take(effectiveLimit)
            .ToListAsync(cancellationToken);

        var readings = entities.Select(r => ToReadingDto(r, sensor)).ToList();

        return Results.Ok(new ReadingHistoryResponse(
            SensorId: sensor.Id,
            SensorName: sensor.Name,
            Unit: sensor.Unit,
            From: fromUtc,
            To: toUtc,
            TotalCount: totalCount,
            Readings: readings));
    }

    public static async Task<IResult> GetRecentAlertsAsync(
        int? limit,
        IotDbContext db,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = Math.Clamp(limit ?? 50, 1, 200);

        var alerts = await db.SensorReadings
            .AsNoTracking()
            .Where(r => r.IsAlert)
            .OrderByDescending(r => r.ProcessedAt)
            .Take(effectiveLimit)
            .Select(r => new AlertNotificationDto(
                r.Id,
                r.SensorId,
                r.Sensor != null ? r.Sensor.Name : r.SensorId,
                r.Sensor != null ? r.Sensor.Unit : string.Empty,
                r.Sensor != null ? r.Sensor.Location : string.Empty,
                r.Value,
                r.AlertThreshold,
                r.AlertStatus,
                r.MeasuredAt,
                r.ProcessedAt,
                r.CorrelationId,
                $"{(r.Sensor != null ? r.Sensor.Name : r.SensorId)} exceeded threshold: {r.Value:0.##} > {r.AlertThreshold:0.##} {(r.Sensor != null ? r.Sensor.Unit : string.Empty)}"))
            .ToListAsync(cancellationToken);

        return Results.Ok(alerts);
    }

    public static async Task<IResult> GetSensorStatsAsync(
        string id,
        DateTimeOffset? from,
        DateTimeOffset? to,
        IotDbContext db,
        CancellationToken cancellationToken)
    {
        var sensor = await db.Sensors
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (sensor is null)
        {
            return Results.NotFound(new { error = $"Sensor '{id}' was not found." });
        }

        var fromUtc = from?.ToUniversalTime();
        var toUtc = to?.ToUniversalTime();

        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value > toUtc.Value)
        {
            return Results.BadRequest(new { error = "'from' timestamp must be earlier than or equal to 'to'." });
        }

        var query = db.SensorReadings
            .AsNoTracking()
            .Where(r => r.SensorId == id);

        if (fromUtc.HasValue)
        {
            query = query.Where(r => r.MeasuredAt >= fromUtc.Value);
        }

        if (toUtc.HasValue)
        {
            query = query.Where(r => r.MeasuredAt <= toUtc.Value);
        }

        var summary = await query
            .GroupBy(r => r.SensorId)
            .Select(g => new
            {
                Total = g.Count(),
                Alerts = g.Sum(r => r.IsAlert ? 1 : 0),
                Min = g.Min(r => r.Value),
                Max = g.Max(r => r.Value),
                Avg = g.Average(r => r.Value),
                Last = g.Max(r => r.MeasuredAt)
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (summary is null)
        {
            return Results.Ok(new SensorStatsDto(
                SensorId: sensor.Id,
                SensorName: sensor.Name,
                Unit: sensor.Unit,
                AlertThreshold: sensor.AlertThreshold,
                From: fromUtc,
                To: toUtc,
                TotalReadings: 0,
                NormalCount: 0,
                AlertCount: 0,
                AlertRatePercent: 0,
                MinValue: null,
                MaxValue: null,
                AverageValue: null,
                LastMeasuredAt: null));
        }

        var normalCount = summary.Total - summary.Alerts;
        var alertRate = summary.Total > 0 ? Math.Round(summary.Alerts * 100.0 / summary.Total, 2) : 0;

        return Results.Ok(new SensorStatsDto(
            SensorId: sensor.Id,
            SensorName: sensor.Name,
            Unit: sensor.Unit,
            AlertThreshold: sensor.AlertThreshold,
            From: fromUtc,
            To: toUtc,
            TotalReadings: summary.Total,
            NormalCount: normalCount,
            AlertCount: summary.Alerts,
            AlertRatePercent: alertRate,
            MinValue: Math.Round(summary.Min, 2),
            MaxValue: Math.Round(summary.Max, 2),
            AverageValue: Math.Round(summary.Avg, 2),
            LastMeasuredAt: summary.Last));
    }

    public static async Task<IResult> GetSystemOverviewStatsAsync(
        IotDbContext db,
        CancellationToken cancellationToken)
    {
        var totalSensors = await db.Sensors.AsNoTracking().CountAsync(cancellationToken);
        var totalReadings = await db.SensorReadings.AsNoTracking().CountAsync(cancellationToken);
        var totalAlerts = await db.SensorReadings.AsNoTracking().CountAsync(r => r.IsAlert, cancellationToken);
        var sensorsWithActiveAlert = await db.Sensors
            .AsNoTracking()
            .CountAsync(
                s => s.Readings
                    .OrderByDescending(r => r.MeasuredAt)
                    .ThenByDescending(r => r.ProcessedAt)
                    .Select(r => r.IsAlert)
                    .FirstOrDefault(),
                cancellationToken);

        return Results.Ok(new SystemOverviewStatsDto(
            TotalSensors: totalSensors,
            TotalReadings: totalReadings,
            TotalAlerts: totalAlerts,
            SensorsWithActiveAlert: sensorsWithActiveAlert,
            GeneratedAt: DateTimeOffset.UtcNow));
    }

    private static string GetCorrelationId(HttpContext context) =>
        context.Items.TryGetValue(CorrelationIdItemKey, out var value) && value is string str && !string.IsNullOrWhiteSpace(str)
            ? str
            : Guid.NewGuid().ToString("N")[..12];

    private static SensorDto ToSensorDto(SensorEntity entity, SensorReadingDto? latestReading) =>
        new(
            entity.Id,
            entity.Name,
            entity.Type,
            entity.Unit,
            entity.Location,
            entity.AlertThreshold,
            entity.CreatedAt,
            entity.UpdatedAt,
            latestReading);

    private static SensorReadingDto ToReadingDto(SensorReadingEntity entity, SensorEntity sensor) =>
        new(
            entity.Id,
            entity.SensorId,
            sensor.Name,
            sensor.Unit,
            entity.MeasuredAt,
            entity.Value,
            entity.AlertThreshold,
            entity.AlertStatus,
            entity.IsAlert,
            entity.CorrelationId,
            entity.ProcessedAt);
}
