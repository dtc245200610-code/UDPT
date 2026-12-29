using System.Text.Json;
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

    private sealed class FakeRabbitMqConnectionManager : IRabbitMqConnectionManager
    {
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
