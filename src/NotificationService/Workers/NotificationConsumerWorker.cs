using System.Text;
using System.Text.Json;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.AspNetCore.SignalR;
using NotificationService.Hubs;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace NotificationService.Workers;

public sealed class NotificationConsumerWorker : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IRabbitMqConnectionManager _connectionManager;
    private readonly IHubContext<AlertHub> _hubContext;
    private readonly ILogger<NotificationConsumerWorker> _logger;

    public NotificationConsumerWorker(
        IRabbitMqConnectionManager connectionManager,
        IHubContext<AlertHub> hubContext,
        ILogger<NotificationConsumerWorker> logger)
    {
        _connectionManager = connectionManager;
        _hubContext = hubContext;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            IChannel? channel = null;
            try
            {
                var connection = await _connectionManager.GetConnectionAsync(stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                await RabbitMqTopology.DeclareAllAsync(channel, stoppingToken);
                await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 10, global: false, cancellationToken: stoppingToken);

                var channelClosedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                channel.ChannelShutdownAsync += (_, ea) =>
                {
                    _logger.LogWarning("NotificationService consumer channel closed: {ReplyText}", ea.ReplyText);
                    channelClosedTcs.TrySetResult();
                    return Task.CompletedTask;
                };

                var readingsConsumer = CreateConsumer<SensorReadingProcessedEvent>(
                    channel,
                    "ReadingUpdated",
                    evt => new SensorReadingDto(
                        evt.ReadingId,
                        evt.SensorId,
                        evt.SensorName,
                        evt.Unit,
                        evt.MeasuredAt,
                        evt.Value,
                        evt.AlertThreshold,
                        evt.AlertStatus,
                        evt.IsAlert,
                        evt.CorrelationId,
                        evt.ProcessedAt),
                    evt => _logger.LogDebug(
                        "Broadcasted ReadingUpdated for {SensorId}: {Value} ({Status}) [CorrelationId={CorrelationId}]",
                        evt.SensorId,
                        evt.Value,
                        evt.AlertStatus,
                        evt.CorrelationId),
                    stoppingToken);

                var alertsConsumer = CreateConsumer<SensorAlertTriggeredEvent>(
                    channel,
                    "AlertTriggered",
                    evt => new AlertNotificationDto(
                        evt.ReadingId,
                        evt.SensorId,
                        evt.SensorName,
                        evt.Unit,
                        evt.Location,
                        evt.Value,
                        evt.AlertThreshold,
                        evt.AlertStatus,
                        evt.MeasuredAt,
                        evt.ProcessedAt,
                        evt.CorrelationId,
                        evt.Message),
                    evt => _logger.LogWarning(
                        "Pushed realtime alert via SignalR for sensor {SensorId}: {Value} > {Threshold} {Unit} (CorrelationId={CorrelationId}).",
                        evt.SensorId,
                        evt.Value,
                        evt.AlertThreshold,
                        evt.Unit,
                        evt.CorrelationId),
                    stoppingToken);

                await channel.BasicConsumeAsync(
                    queue: RabbitMqTopology.NotificationReadingsQueue,
                    autoAck: false,
                    consumer: readingsConsumer,
                    cancellationToken: stoppingToken);

                await channel.BasicConsumeAsync(
                    queue: RabbitMqTopology.NotificationAlertsQueue,
                    autoAck: false,
                    consumer: alertsConsumer,
                    cancellationToken: stoppingToken);

                _logger.LogInformation(
                    "NotificationService is listening on '{ReadingsQueue}' and '{AlertsQueue}'.",
                    RabbitMqTopology.NotificationReadingsQueue,
                    RabbitMqTopology.NotificationAlertsQueue);

                await Task.WhenAny(Task.Delay(Timeout.Infinite, stoppingToken), channelClosedTcs.Task);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "NotificationService consumer loop error. Reconnecting in 3s...");
            }
            finally
            {
                if (channel is not null)
                {
                    try
                    {
                        await channel.DisposeAsync();
                    }
                    catch
                    {
                        // Ignore disposal errors on closed channel.
                    }
                }
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private AsyncEventingBasicConsumer CreateConsumer<TEvent>(
        IChannel channel,
        string hubMethod,
        Func<TEvent, object> mapPayload,
        Action<TEvent> onBroadcasted,
        CancellationToken stoppingToken)
    {
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, eventArgs) =>
        {
            var json = Encoding.UTF8.GetString(eventArgs.Body.Span);
            TEvent? evt;

            try
            {
                evt = JsonSerializer.Deserialize<TEvent>(json, JsonOptions);
            }
            catch (JsonException ex)
            {
                _logger.LogError(
                    ex,
                    "Malformed {EventType} (DeliveryTag={Tag}). Dropping.",
                    typeof(TEvent).Name,
                    eventArgs.DeliveryTag);
                await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: false);
                return;
            }

            if (evt is null)
            {
                await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: false);
                return;
            }

            try
            {
                var payload = mapPayload(evt);
                await _hubContext.Clients.All.SendAsync(hubMethod, payload, stoppingToken);
                await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                onBroadcasted(evt);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Error broadcasting {EventType} via SignalR method '{HubMethod}'. Requeueing...",
                    typeof(TEvent).Name,
                    hubMethod);
                await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: true);
            }
        };

        return consumer;
    }

    private async Task SafeNackAsync(IChannel channel, ulong deliveryTag, bool requeue)
    {
        try
        {
            if (channel.IsOpen)
            {
                await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: requeue);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to NACK delivery tag {DeliveryTag}.", deliveryTag);
        }
    }
}
