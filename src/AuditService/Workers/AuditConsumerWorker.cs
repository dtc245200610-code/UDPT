using System.Text;
using System.Text.Json;
using AuditService.Services;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace AuditService.Workers;

public sealed class AuditConsumerWorker : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IRabbitMqConnectionManager _connectionManager;
    private readonly AuditTrailStore _auditStore;
    private readonly ILogger<AuditConsumerWorker> _logger;

    public AuditConsumerWorker(
        IRabbitMqConnectionManager connectionManager,
        AuditTrailStore auditStore,
        ILogger<AuditConsumerWorker> logger)
    {
        _connectionManager = connectionManager;
        _auditStore = auditStore;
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
                    _logger.LogWarning("AuditService consumer channel closed: {ReplyText}", ea.ReplyText);
                    channelClosedTcs.TrySetResult();
                    return Task.CompletedTask;
                };

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, eventArgs) =>
                    await HandleAlertAsync(channel, eventArgs, stoppingToken);

                await channel.BasicConsumeAsync(
                    queue: RabbitMqTopology.AuditAlertsQueue,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                _logger.LogInformation("AuditService is listening on queue '{Queue}'.", RabbitMqTopology.AuditAlertsQueue);

                await Task.WhenAny(Task.Delay(Timeout.Infinite, stoppingToken), channelClosedTcs.Task);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "AuditService consumer error. Reconnecting in 3s...");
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

    private async Task HandleAlertAsync(
        IChannel channel,
        BasicDeliverEventArgs eventArgs,
        CancellationToken stoppingToken)
    {
        var json = Encoding.UTF8.GetString(eventArgs.Body.Span);
        SensorAlertTriggeredEvent? alertEvent;

        try
        {
            alertEvent = JsonSerializer.Deserialize<SensorAlertTriggeredEvent>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Malformed alert event in AuditService (DeliveryTag={Tag}). Dropping.", eventArgs.DeliveryTag);
            await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: false);
            return;
        }

        if (alertEvent is null)
        {
            await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: false);
            return;
        }

        using var scope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = alertEvent.CorrelationId,
            ["ReadingId"] = alertEvent.ReadingId,
            ["SensorId"] = alertEvent.SensorId
        });

        try
        {
            var recorded = await _auditStore.RecordAlertAsync(alertEvent, stoppingToken);
            await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);

            if (recorded)
            {
                _logger.LogInformation(
                    "Audited alert for {SensorId}: {Value} > {Threshold} {Unit} (TotalAudited={Total}).",
                    alertEvent.SensorId,
                    alertEvent.Value,
                    alertEvent.AlertThreshold,
                    alertEvent.Unit,
                    _auditStore.TotalRecorded);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist audit entry for reading {ReadingId}. Requeueing...", alertEvent.ReadingId);
            await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: true);
        }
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
