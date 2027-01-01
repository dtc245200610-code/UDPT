using System.Text;
using System.Text.Json;
using AuditService.Services;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MonitorWorker.Services;
using RabbitMQ.Client;
using SensorApi.Endpoints;
using SensorApi.Messaging;
using SensorData;

namespace IotSensorMonitoring.Tests;

public sealed class IotMonitoringTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static IotDbContext CreateInMemoryDb(string dbName)
    {
        var options = new DbContextOptionsBuilder<IotDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new IotDbContext(options);
    }

    private static DefaultHttpContext CreateHttpContext(string correlationId = "test-corr-01")
    {
        var services = new ServiceCollection()
            .AddLogging()
            .BuildServiceProvider();

        var context = new DefaultHttpContext
        {
            RequestServices = services
        };
        context.Response.Body = new MemoryStream();
        context.Items[SensorEndpoints.CorrelationIdItemKey] = correlationId;
        return context;
    }

    private static async Task<T?> ReadResponseBodyAsync<T>(HttpContext context)
    {
        context.Response.Body.Seek(0, SeekOrigin.Begin);
        return await JsonSerializer.DeserializeAsync<T>(context.Response.Body, JsonOptions);
    }

    [Theory]
    [InlineData(25.0, 35.0, false, AlertStatuses.Normal)]
    [InlineData(35.0, 35.0, false, AlertStatuses.Normal)]
    [InlineData(35.01, 35.0, true, AlertStatuses.Alert)]
    public void ThresholdEvaluator_EvaluatesCorrectly(
        double value,
        double threshold,
        bool expectedAlert,
        string expectedStatus)
    {
        var (isAlert, status) = ThresholdEvaluator.Evaluate(value, threshold);

        Assert.Equal(expectedAlert, isAlert);
        Assert.Equal(expectedStatus, status);
    }

    [Fact]
    public async Task ReadingProcessor_NormalReading_SavesAndPublishesProcessedOnly()
    {
        await using var db = CreateInMemoryDb(nameof(ReadingProcessor_NormalReading_SavesAndPublishesProcessedOnly));
        db.Sensors.Add(new SensorEntity
        {
            Id = "temp-01",
            Name = "Temp Sensor",
            Type = "Temperature",
            Unit = "°C",
            Location = "Server Room",
            AlertThreshold = 35.0,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var fakeRabbit = new FakeRabbitMqConnectionManager();
        var processor = new ReadingProcessor(db, fakeRabbit, NullLogger<ReadingProcessor>.Instance);

        var readingId = Guid.NewGuid();
        var outcome = await processor.ProcessAsync(new SensorReadingReceivedEvent(
            ReadingId: readingId,
            SensorId: "temp-01",
            SensorName: "Temp Sensor",
            Unit: "°C",
            Location: "Server Room",
            Value: 28.4,
            AlertThreshold: 35.0,
            MeasuredAt: DateTimeOffset.UtcNow,
            ReceivedAt: DateTimeOffset.UtcNow,
            CorrelationId: "corr-normal"));

        Assert.Equal(ReadingProcessOutcome.Processed, outcome);
        var saved = await db.SensorReadings.SingleAsync();
        Assert.Equal(readingId, saved.Id);
        Assert.Equal(AlertStatuses.Normal, saved.AlertStatus);
        Assert.False(saved.IsAlert);

        Assert.Single(fakeRabbit.PublishedMessages);
        Assert.Equal(RabbitMqTopology.ReadingProcessedRoutingKey, fakeRabbit.PublishedMessages[0].RoutingKey);
    }

    [Fact]
    public async Task ReadingProcessor_ExceedingThreshold_PublishesProcessedAndAlertAndIsIdempotent()
    {
        await using var db = CreateInMemoryDb(nameof(ReadingProcessor_ExceedingThreshold_PublishesProcessedAndAlertAndIsIdempotent));
        db.Sensors.Add(new SensorEntity
        {
            Id = "temp-02",
            Name = "Warehouse Temp",
            Type = "Temperature",
            Unit = "°C",
            Location = "Warehouse",
            AlertThreshold = 30.0,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var fakeRabbit = new FakeRabbitMqConnectionManager();
        var processor = new ReadingProcessor(db, fakeRabbit, NullLogger<ReadingProcessor>.Instance);

        var readingEvent = new SensorReadingReceivedEvent(
            ReadingId: Guid.NewGuid(),
            SensorId: "temp-02",
            SensorName: "Warehouse Temp",
            Unit: "°C",
            Location: "Warehouse",
            Value: 38.9,
            AlertThreshold: 30.0,
            MeasuredAt: DateTimeOffset.UtcNow,
            ReceivedAt: DateTimeOffset.UtcNow,
            CorrelationId: "corr-alert");

        var firstOutcome = await processor.ProcessAsync(readingEvent);
        var secondOutcome = await processor.ProcessAsync(readingEvent);

        Assert.Equal(ReadingProcessOutcome.Processed, firstOutcome);
        Assert.Equal(ReadingProcessOutcome.DuplicateSkipped, secondOutcome);

        var savedCount = await db.SensorReadings.CountAsync();
        Assert.Equal(1, savedCount);

        Assert.Equal(2, fakeRabbit.PublishedMessages.Count);
        Assert.Contains(fakeRabbit.PublishedMessages, m => m.RoutingKey == RabbitMqTopology.ReadingProcessedRoutingKey);
        Assert.Contains(fakeRabbit.PublishedMessages, m => m.RoutingKey == RabbitMqTopology.AlertTriggeredRoutingKey);
    }

    [Fact]
    public async Task ReadingProcessor_UnknownSensor_ReturnsInvalidSensorForDlq()
    {
        await using var db = CreateInMemoryDb(nameof(ReadingProcessor_UnknownSensor_ReturnsInvalidSensorForDlq));
        var fakeRabbit = new FakeRabbitMqConnectionManager();
        var processor = new ReadingProcessor(db, fakeRabbit, NullLogger<ReadingProcessor>.Instance);

        var outcome = await processor.ProcessAsync(new SensorReadingReceivedEvent(
            ReadingId: Guid.NewGuid(),
            SensorId: "missing-sensor",
            SensorName: "Missing",
            Unit: "°C",
            Location: "Nowhere",
            Value: 99.0,
            AlertThreshold: 50.0,
            MeasuredAt: DateTimeOffset.UtcNow,
            ReceivedAt: DateTimeOffset.UtcNow,
            CorrelationId: "corr-missing"));

        Assert.Equal(ReadingProcessOutcome.InvalidSensor, outcome);
        Assert.Empty(db.SensorReadings);
        Assert.Empty(fakeRabbit.PublishedMessages);
    }

    [Fact]
    public async Task SensorEndpoints_CreateAndConflictAndQueryHistory_WorkCorrectly()
    {
        await using var db = CreateInMemoryDb(nameof(SensorEndpoints_CreateAndConflictAndQueryHistory_WorkCorrectly));
        var loggerFactory = NullLoggerFactory.Instance;

        // 1. POST /sensors -> 201 Created
        var createCtx = CreateHttpContext("corr-create");
        var createResult = await SensorEndpoints.CreateSensorAsync(
            new CreateSensorRequest("co2-01", "CO2 Room 1", "AirQuality", "ppm", "Floor 1", 1000),
            db,
            createCtx,
            loggerFactory,
            CancellationToken.None);
        await createResult.ExecuteAsync(createCtx);
        Assert.Equal(StatusCodes.Status201Created, createCtx.Response.StatusCode);

        // 2. Duplicate POST /sensors -> 409 Conflict
        var dupCtx = CreateHttpContext("corr-dup");
        var dupResult = await SensorEndpoints.CreateSensorAsync(
            new CreateSensorRequest("co2-01", "CO2 Duplicate", "AirQuality", "ppm", "Floor 1", 1000),
            db,
            dupCtx,
            loggerFactory,
            CancellationToken.None);
        await dupResult.ExecuteAsync(dupCtx);
        Assert.Equal(StatusCodes.Status409Conflict, dupCtx.Response.StatusCode);

        // 3. Seed readings across time and verify latest + time-range + status filtering
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-30);
        db.SensorReadings.AddRange(
            new SensorReadingEntity
            {
                Id = Guid.NewGuid(),
                SensorId = "co2-01",
                MeasuredAt = t0,
                Value = 650,
                AlertThreshold = 1000,
                AlertStatus = AlertStatuses.Normal,
                IsAlert = false,
                CorrelationId = "c1",
                ProcessedAt = t0.AddSeconds(1)
            },
            new SensorReadingEntity
            {
                Id = Guid.NewGuid(),
                SensorId = "co2-01",
                MeasuredAt = t0.AddMinutes(10),
                Value = 1250,
                AlertThreshold = 1000,
                AlertStatus = AlertStatuses.Alert,
                IsAlert = true,
                CorrelationId = "c2",
                ProcessedAt = t0.AddMinutes(10).AddSeconds(1)
            },
            new SensorReadingEntity
            {
                Id = Guid.NewGuid(),
                SensorId = "co2-01",
                MeasuredAt = t0.AddMinutes(20),
                Value = 780,
                AlertThreshold = 1000,
                AlertStatus = AlertStatuses.Normal,
                IsAlert = false,
                CorrelationId = "c3",
                ProcessedAt = t0.AddMinutes(20).AddSeconds(1)
            });
        await db.SaveChangesAsync();

        // GET /sensors/{id}/readings/latest
        var latestCtx = CreateHttpContext();
        var latestResult = await SensorEndpoints.GetLatestReadingAsync("co2-01", db, CancellationToken.None);
        await latestResult.ExecuteAsync(latestCtx);
        Assert.Equal(StatusCodes.Status200OK, latestCtx.Response.StatusCode);
        var latestDto = await ReadResponseBodyAsync<SensorReadingDto>(latestCtx);
        Assert.NotNull(latestDto);
        Assert.Equal(780, latestDto!.Value);

        // GET /sensors/{id}/readings?from=...&to=...&status=Alert
        var historyCtx = CreateHttpContext();
        var historyResult = await SensorEndpoints.GetReadingHistoryAsync(
            "co2-01",
            from: t0.AddMinutes(5),
            to: t0.AddMinutes(25),
            status: AlertStatuses.Alert,
            limit: 50,
            db: db,
            cancellationToken: CancellationToken.None);
        await historyResult.ExecuteAsync(historyCtx);
        Assert.Equal(StatusCodes.Status200OK, historyCtx.Response.StatusCode);

        var history = await ReadResponseBodyAsync<ReadingHistoryResponse>(historyCtx);
        Assert.NotNull(history);
        Assert.Equal(1, history!.TotalCount);
        Assert.Single(history.Readings);
        Assert.Equal(1250, history.Readings[0].Value);
    }

    [Fact]
    public async Task SensorEndpoints_SubmitReading_QueuesAndHandlesBrokerOutageGracefully()
    {
        await using var db = CreateInMemoryDb(nameof(SensorEndpoints_SubmitReading_QueuesAndHandlesBrokerOutageGracefully));
        db.Sensors.Add(new SensorEntity
        {
            Id = "power-01",
            Name = "Power Meter",
            Type = "Power",
            Unit = "kW",
            Location = "Panel A",
            AlertThreshold = 80,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var loggerFactory = NullLoggerFactory.Instance;

        // Healthy broker -> 202 Accepted
        var healthyPublisher = new FakeReadingPublisher(shouldFail: false);
        var okCtx = CreateHttpContext("corr-ok");
        var okResult = await SensorEndpoints.SubmitReadingAsync(
            "power-01",
            new SubmitReadingRequest(85.5, null),
            db,
            healthyPublisher,
            okCtx,
            loggerFactory,
            CancellationToken.None);
        await okResult.ExecuteAsync(okCtx);
        Assert.Equal(StatusCodes.Status202Accepted, okCtx.Response.StatusCode);
        Assert.Single(healthyPublisher.PublishedEvents);

        // Broker down -> 503 Service Unavailable
        var failingPublisher = new FakeReadingPublisher(shouldFail: true);
        var downCtx = CreateHttpContext("corr-down");
        var downResult = await SensorEndpoints.SubmitReadingAsync(
            "power-01",
            new SubmitReadingRequest(85.5, null),
            db,
            failingPublisher,
            downCtx,
            loggerFactory,
            CancellationToken.None);
        await downResult.ExecuteAsync(downCtx);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, downCtx.Response.StatusCode);
    }

    [Fact]
    public void RabbitMqHeaders_GetRetryCount_HandlesAllHeaderTypes()
    {
        Assert.Equal(0, RabbitMqHeaders.GetRetryCount(null));
        Assert.Equal(0, RabbitMqHeaders.GetRetryCount(new Dictionary<string, object?>()));
        Assert.Equal(2, RabbitMqHeaders.GetRetryCount(new Dictionary<string, object?> { [RabbitMqHeaders.RetryCount] = 2 }));
        Assert.Equal(3, RabbitMqHeaders.GetRetryCount(new Dictionary<string, object?> { [RabbitMqHeaders.RetryCount] = 3L }));
        Assert.Equal(4, RabbitMqHeaders.GetRetryCount(new Dictionary<string, object?>
        {
            [RabbitMqHeaders.RetryCount] = Encoding.UTF8.GetBytes("4")
        }));
        Assert.Equal(0, RabbitMqHeaders.GetRetryCount(new Dictionary<string, object?> { [RabbitMqHeaders.RetryCount] = -5 }));
    }

    [Fact]
    public async Task SensorEndpoints_GetStats_ReturnsAggregatesAndOverviewCorrectly()
    {
        await using var db = CreateInMemoryDb(nameof(SensorEndpoints_GetStats_ReturnsAggregatesAndOverviewCorrectly));
        var now = DateTimeOffset.UtcNow;

        db.Sensors.AddRange(
            new SensorEntity
            {
                Id = "temp-stats",
                Name = "Server Temp",
                Type = "Temperature",
                Unit = "°C",
                Location = "Room A",
                AlertThreshold = 30.0,
                CreatedAt = now.AddHours(-2),
                UpdatedAt = now.AddHours(-2)
            },
            new SensorEntity
            {
                Id = "hum-stats",
                Name = "Lab Humidity",
                Type = "Humidity",
                Unit = "%",
                Location = "Room B",
                AlertThreshold = 70.0,
                CreatedAt = now.AddHours(-1),
                UpdatedAt = now.AddHours(-1)
            });

        db.SensorReadings.AddRange(
            new SensorReadingEntity
            {
                Id = Guid.NewGuid(),
                SensorId = "temp-stats",
                MeasuredAt = now.AddMinutes(-30),
                Value = 25.0,
                AlertThreshold = 30.0,
                AlertStatus = AlertStatuses.Normal,
                IsAlert = false,
                CorrelationId = "s1",
                ProcessedAt = now.AddMinutes(-30)
            },
            new SensorReadingEntity
            {
                Id = Guid.NewGuid(),
                SensorId = "temp-stats",
                MeasuredAt = now.AddMinutes(-20),
                Value = 35.0,
                AlertThreshold = 30.0,
                AlertStatus = AlertStatuses.Alert,
                IsAlert = true,
                CorrelationId = "s2",
                ProcessedAt = now.AddMinutes(-20)
            },
            new SensorReadingEntity
            {
                Id = Guid.NewGuid(),
                SensorId = "temp-stats",
                MeasuredAt = now.AddMinutes(-10),
                Value = 30.0,
                AlertThreshold = 30.0,
                AlertStatus = AlertStatuses.Normal,
                IsAlert = false,
                CorrelationId = "s3",
                ProcessedAt = now.AddMinutes(-10)
            });
        await db.SaveChangesAsync();

        var statsCtx = CreateHttpContext();
        var statsResult = await SensorEndpoints.GetSensorStatsAsync(
            "temp-stats",
            from: null,
            to: null,
            db: db,
            cancellationToken: CancellationToken.None);
        await statsResult.ExecuteAsync(statsCtx);
        Assert.Equal(StatusCodes.Status200OK, statsCtx.Response.StatusCode);

        var statsDto = await ReadResponseBodyAsync<SensorStatsDto>(statsCtx);
        Assert.NotNull(statsDto);
        Assert.Equal(3, statsDto!.TotalReadings);
        Assert.Equal(2, statsDto.NormalCount);
        Assert.Equal(1, statsDto.AlertCount);
        Assert.Equal(25.0, statsDto.MinValue);
        Assert.Equal(35.0, statsDto.MaxValue);
        Assert.Equal(30.0, statsDto.AverageValue);

        var overviewCtx = CreateHttpContext();
        var overviewResult = await SensorEndpoints.GetSystemOverviewStatsAsync(db, CancellationToken.None);
        await overviewResult.ExecuteAsync(overviewCtx);
        Assert.Equal(StatusCodes.Status200OK, overviewCtx.Response.StatusCode);

        var overviewDto = await ReadResponseBodyAsync<SystemOverviewStatsDto>(overviewCtx);
        Assert.NotNull(overviewDto);
        Assert.Equal(2, overviewDto!.TotalSensors);
        Assert.Equal(3, overviewDto.TotalReadings);
        Assert.Equal(1, overviewDto.TotalAlerts);
        Assert.Equal(0, overviewDto.SensorsWithActiveAlert);
    }

    [Fact]
    public async Task AuditTrailStore_RecordsIdempotentlyAndPersistsToDisk()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "iot-audit-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var readingId = Guid.NewGuid();
            var alertEvent = new SensorAlertTriggeredEvent(
                ReadingId: readingId,
                SensorId: "temp-01",
                SensorName: "Server Temp",
                Unit: "°C",
                Location: "Room A",
                Value: 41.2,
                AlertThreshold: 35.0,
                AlertStatus: AlertStatuses.Alert,
                MeasuredAt: DateTimeOffset.UtcNow,
                ProcessedAt: DateTimeOffset.UtcNow,
                CorrelationId: "audit-corr-1",
                Message: "Over threshold");

            using (var store = new AuditTrailStore(tempDir, maxInMemoryEntries: 50))
            {
                var first = await store.RecordAlertAsync(alertEvent);
                var duplicate = await store.RecordAlertAsync(alertEvent);

                Assert.True(first);
                Assert.False(duplicate);
                Assert.Equal(1, store.TotalRecorded);
            }

            // Reload from alerts.jsonl into a new store instance
            using var reloadedStore = new AuditTrailStore(tempDir, maxInMemoryEntries: 50);
            Assert.Equal(1, reloadedStore.TotalRecorded);
            var summary = await reloadedStore.GetSummaryAsync();
            Assert.Equal(1, summary.TotalAlertsRecorded);
            var sensorRow = Assert.Single(summary.AlertsBySensor);
            Assert.Equal("temp-01", sensorRow.SensorId);
            Assert.Equal(1, sensorRow.AlertCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SensorEndpoints_UpdateThreshold_UpdatesValueAndHandlesMissingSensor()
    {
        await using var db = CreateInMemoryDb(nameof(SensorEndpoints_UpdateThreshold_UpdatesValueAndHandlesMissingSensor));
        db.Sensors.Add(new SensorEntity
        {
            Id = "temp-upd",
            Name = "Temp Update",
            Type = "Temperature",
            Unit = "°C",
            Location = "Lab",
            AlertThreshold = 30.0,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var okCtx = CreateHttpContext("corr-upd");
        var okResult = await SensorEndpoints.UpdateThresholdAsync(
            "temp-upd",
            new UpdateThresholdRequest(42.5),
            db,
            okCtx,
            NullLoggerFactory.Instance,
            CancellationToken.None);
        await okResult.ExecuteAsync(okCtx);
        Assert.Equal(StatusCodes.Status200OK, okCtx.Response.StatusCode);

        var updated = await ReadResponseBodyAsync<SensorDto>(okCtx);
        Assert.NotNull(updated);
        Assert.Equal(42.5, updated!.AlertThreshold);

        var missCtx = CreateHttpContext("corr-miss");
        var missResult = await SensorEndpoints.UpdateThresholdAsync(
            "does-not-exist",
            new UpdateThresholdRequest(20.0),
            db,
            missCtx,
            NullLoggerFactory.Instance,
            CancellationToken.None);
        await missResult.ExecuteAsync(missCtx);
        Assert.Equal(StatusCodes.Status404NotFound, missCtx.Response.StatusCode);
    }

    [Fact]
    public async Task SensorEndpoints_GetReadingHistory_ValidatesTimeRangeAndStatusFilter()
    {
        await using var db = CreateInMemoryDb(nameof(SensorEndpoints_GetReadingHistory_ValidatesTimeRangeAndStatusFilter));
        db.Sensors.Add(new SensorEntity
        {
            Id = "hum-val",
            Name = "Humidity Validation",
            Type = "Humidity",
            Unit = "%",
            Location = "Storage",
            AlertThreshold = 75.0,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;

        // Invalid range: from > to -> 400
        var badRangeCtx = CreateHttpContext();
        var badRangeResult = await SensorEndpoints.GetReadingHistoryAsync(
            "hum-val",
            from: now,
            to: now.AddMinutes(-10),
            status: null,
            limit: null,
            db: db,
            cancellationToken: CancellationToken.None);
        await badRangeResult.ExecuteAsync(badRangeCtx);
        Assert.Equal(StatusCodes.Status400BadRequest, badRangeCtx.Response.StatusCode);

        // Invalid status filter -> 400
        var badStatusCtx = CreateHttpContext();
        var badStatusResult = await SensorEndpoints.GetReadingHistoryAsync(
            "hum-val",
            from: null,
            to: null,
            status: "Critical",
            limit: null,
            db: db,
            cancellationToken: CancellationToken.None);
        await badStatusResult.ExecuteAsync(badStatusCtx);
        Assert.Equal(StatusCodes.Status400BadRequest, badStatusCtx.Response.StatusCode);

        // Missing sensor -> 404
        var notFoundCtx = CreateHttpContext();
        var notFoundResult = await SensorEndpoints.GetReadingHistoryAsync(
            "unknown-id",
            from: null,
            to: null,
            status: null,
            limit: null,
            db: db,
            cancellationToken: CancellationToken.None);
        await notFoundResult.ExecuteAsync(notFoundCtx);
        Assert.Equal(StatusCodes.Status404NotFound, notFoundCtx.Response.StatusCode);
    }

    [Fact]
    public async Task SensorEndpoints_GetRecentAlerts_OrdersNewestFirstAndExcludesNormal()
    {
        await using var db = CreateInMemoryDb(nameof(SensorEndpoints_GetRecentAlerts_OrdersNewestFirstAndExcludesNormal));
        var now = DateTimeOffset.UtcNow;

        db.Sensors.Add(new SensorEntity
        {
            Id = "co2-alerts",
            Name = "CO2 Monitor",
            Type = "AirQuality",
            Unit = "ppm",
            Location = "Office",
            AlertThreshold = 1000,
            CreatedAt = now,
            UpdatedAt = now
        });

        db.SensorReadings.AddRange(
            new SensorReadingEntity
            {
                Id = Guid.NewGuid(),
                SensorId = "co2-alerts",
                MeasuredAt = now.AddMinutes(-15),
                Value = 1100,
                AlertThreshold = 1000,
                AlertStatus = AlertStatuses.Alert,
                IsAlert = true,
                CorrelationId = "a1",
                ProcessedAt = now.AddMinutes(-15)
            },
            new SensorReadingEntity
            {
                Id = Guid.NewGuid(),
                SensorId = "co2-alerts",
                MeasuredAt = now.AddMinutes(-10),
                Value = 700,
                AlertThreshold = 1000,
                AlertStatus = AlertStatuses.Normal,
                IsAlert = false,
                CorrelationId = "n1",
                ProcessedAt = now.AddMinutes(-10)
            },
            new SensorReadingEntity
            {
                Id = Guid.NewGuid(),
                SensorId = "co2-alerts",
                MeasuredAt = now.AddMinutes(-5),
                Value = 1400,
                AlertThreshold = 1000,
                AlertStatus = AlertStatuses.Alert,
                IsAlert = true,
                CorrelationId = "a2",
                ProcessedAt = now.AddMinutes(-5)
            });
        await db.SaveChangesAsync();

        var ctx = CreateHttpContext();
        var result = await SensorEndpoints.GetRecentAlertsAsync(limit: 10, db: db, cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(ctx);
        Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);

        var alerts = await ReadResponseBodyAsync<List<AlertNotificationDto>>(ctx);
        Assert.NotNull(alerts);
        Assert.Equal(2, alerts!.Count);
        Assert.Equal(1400, alerts[0].Value);
        Assert.Equal(1100, alerts[1].Value);
    }

    [Fact]
    public async Task SensorEndpoints_GetHealth_ReportsHealthyAndDegradedRabbitMq()
    {
        await using var db = CreateInMemoryDb(nameof(SensorEndpoints_GetHealth_ReportsHealthyAndDegradedRabbitMq));
        var fakeRabbit = new FakeRabbitMqConnectionManager { IsConnected = true };

        var healthyCtx = CreateHttpContext();
        var healthyResult = await SensorEndpoints.GetHealthAsync(db, fakeRabbit, CancellationToken.None);
        await healthyResult.ExecuteAsync(healthyCtx);
        Assert.Equal(StatusCodes.Status200OK, healthyCtx.Response.StatusCode);

        using (var doc = await JsonDocument.ParseAsync(new MemoryStream(((MemoryStream)healthyCtx.Response.Body).ToArray())))
        {
            Assert.Equal("Healthy", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Connected", doc.RootElement.GetProperty("rabbitMq").GetString());
        }

        fakeRabbit.IsConnected = false;
        var degradedCtx = CreateHttpContext();
        var degradedResult = await SensorEndpoints.GetHealthAsync(db, fakeRabbit, CancellationToken.None);
        await degradedResult.ExecuteAsync(degradedCtx);
        Assert.Equal(StatusCodes.Status200OK, degradedCtx.Response.StatusCode);

        using (var doc = await JsonDocument.ParseAsync(new MemoryStream(((MemoryStream)degradedCtx.Response.Body).ToArray())))
        {
            Assert.Equal("Degraded", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("Reconnecting", doc.RootElement.GetProperty("rabbitMq").GetString());
        }
    }

    private sealed class FakeRabbitMqConnectionManager : IRabbitMqConnectionManager
    {
        public bool IsConnected { get; set; } = true;
        public List<(string Exchange, string RoutingKey, object Payload, string MessageId, string CorrelationId)> PublishedMessages { get; } = [];

        public Task<IConnection> GetConnectionAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task PublishJsonAsync<T>(
            string exchange,
            string routingKey,
            T payload,
            string messageId,
            string correlationId,
            CancellationToken cancellationToken = default) =>
            PublishJsonAsync(exchange, routingKey, payload, messageId, correlationId, headers: null, cancellationToken);

        public Task PublishJsonAsync<T>(
            string exchange,
            string routingKey,
            T payload,
            string messageId,
            string correlationId,
            IDictionary<string, object?>? headers,
            CancellationToken cancellationToken = default)
        {
            PublishedMessages.Add((exchange, routingKey, payload!, messageId, correlationId));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeReadingPublisher : ISensorReadingPublisher
    {
        private readonly bool _shouldFail;

        public FakeReadingPublisher(bool shouldFail) => _shouldFail = shouldFail;

        public List<SensorReadingReceivedEvent> PublishedEvents { get; } = [];

        public Task PublishReadingReceivedAsync(SensorReadingReceivedEvent readingEvent, CancellationToken cancellationToken = default)
        {
            if (_shouldFail)
            {
                throw new InvalidOperationException("Simulated RabbitMQ outage.");
            }

            PublishedEvents.Add(readingEvent);
            return Task.CompletedTask;
        }
    }
}
