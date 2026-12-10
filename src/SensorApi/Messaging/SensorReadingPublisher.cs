using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.Extensions.Options;

namespace SensorApi.Messaging;

public interface ISensorReadingPublisher
{
    Task PublishReadingReceivedAsync(SensorReadingReceivedEvent readingEvent, CancellationToken cancellationToken = default);
}

public sealed class SensorReadingPublisher : ISensorReadingPublisher
{
    private readonly IRabbitMqConnectionManager _connectionManager;
    private readonly ILogger<SensorReadingPublisher> _logger;
    private readonly TimeSpan _publishTimeout;

    public SensorReadingPublisher(
        IRabbitMqConnectionManager connectionManager,
        IConfiguration configuration,
        ILogger<SensorReadingPublisher> logger)
    {
        _connectionManager = connectionManager;
        _logger = logger;
        var timeoutSeconds = configuration.GetValue("Messaging:PublishTimeoutSeconds", 4);
        _publishTimeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 30));
    }

    public async Task PublishReadingReceivedAsync(
        SensorReadingReceivedEvent readingEvent,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_publishTimeout);

        await _connectionManager.PublishJsonAsync(
            exchange: RabbitMqTopology.EventsExchange,
            routingKey: RabbitMqTopology.ReadingReceivedRoutingKey,
            payload: readingEvent,
            messageId: readingEvent.ReadingId.ToString(),
            correlationId: readingEvent.CorrelationId,
            cancellationToken: timeoutCts.Token);

        _logger.LogInformation(
            "Published reading {ReadingId} for sensor {SensorId} (Value={Value}, Threshold={Threshold}, CorrelationId={CorrelationId}) to RabbitMQ.",
            readingEvent.ReadingId,
            readingEvent.SensorId,
            readingEvent.Value,
            readingEvent.AlertThreshold,
            readingEvent.CorrelationId);
    }
}
