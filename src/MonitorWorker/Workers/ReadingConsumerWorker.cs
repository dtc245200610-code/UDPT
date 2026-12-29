using System.Text;
using System.Text.Json;
using BuildingBlocks.Contracts;
using BuildingBlocks.Messaging;
using Microsoft.Extensions.Options;
using MonitorWorker.Services;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace MonitorWorker.Workers;

public sealed class ReadingConsumerWorker : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IRabbitMqConnectionManager _connectionManager;
    private readonly IConfiguration _configuration;
    private readonly RabbitMqOptions _rabbitOptions;
    private readonly ILogger<ReadingConsumerWorker> _logger;

    public ReadingConsumerWorker(
        IServiceScopeFactory scopeFactory,
        IRabbitMqConnectionManager connectionManager,
        IConfiguration configuration,
        IOptions<RabbitMqOptions> rabbitOptions,
        ILogger<ReadingConsumerWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _connectionManager = connectionManager;
        _configuration = configuration;
        _rabbitOptions = rabbitOptions.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var prefetchCount = (ushort)Math.Clamp(_configuration.GetValue("Worker:PrefetchCount", 1), 1, 100);

        while (!stoppingToken.IsCancellationRequested)
        {
            IChannel? channel = null;
            try
            {
                var connection = await _connectionManager.GetConnectionAsync(stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                await RabbitMqTopology.DeclareAllAsync(channel, stoppingToken);
                await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: prefetchCount, global: false, cancellationToken: stoppingToken);

                var channelClosedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                channel.ChannelShutdownAsync += (_, ea) =>
                {
                    _logger.LogWarning("MonitorWorker consumer channel closed: {ReplyText}", ea.ReplyText);
                    channelClosedTcs.TrySetResult();
                    return Task.CompletedTask;
                };

                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.ReceivedAsync += async (_, eventArgs) =>
                {
                    await HandleMessageAsync(channel, eventArgs, stoppingToken);
                };

                await channel.BasicConsumeAsync(
                    queue: RabbitMqTopology.SensorReadingsQueue,
                    autoAck: false,
                    consumer: consumer,
                    cancellationToken: stoppingToken);

                _logger.LogInformation(
                    "MonitorWorker is listening on queue '{Queue}' (prefetch={Prefetch}).",
                    RabbitMqTopology.SensorReadingsQueue,
                    prefetchCount);

                await Task.WhenAny(Task.Delay(Timeout.Infinite, stoppingToken), channelClosedTcs.Task);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "MonitorWorker consumer loop error. Reconnecting in 3s...");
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
                        // Ignore channel disposal errors during reconnect/shutdown.
                    }
                }
            }

            if (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
            }
        }
    }

    private async Task HandleMessageAsync(
        IChannel channel,
        BasicDeliverEventArgs eventArgs,
        CancellationToken stoppingToken)
    {
        var json = Encoding.UTF8.GetString(eventArgs.Body.Span);
        SensorReadingReceivedEvent? readingEvent;

        try
        {
            readingEvent = JsonSerializer.Deserialize<SensorReadingReceivedEvent>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogError(
                ex,
                "Malformed JSON message (DeliveryTag={DeliveryTag}). Routing to DLQ.",
                eventArgs.DeliveryTag);
            await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: false);
            return;
        }

        if (readingEvent is null)
        {
            _logger.LogError(
                "Null payload message (DeliveryTag={DeliveryTag}). Routing to DLQ.",
                eventArgs.DeliveryTag);
            await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: false);
            return;
        }

        using var logScope = _logger.BeginScope(new Dictionary<string, object>
        {
            ["CorrelationId"] = readingEvent.CorrelationId,
            ["ReadingId"] = readingEvent.ReadingId,
            ["SensorId"] = readingEvent.SensorId
        });

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var processor = scope.ServiceProvider.GetRequiredService<IReadingProcessor>();
            var outcome = await processor.ProcessAsync(readingEvent, stoppingToken);

            switch (outcome)
            {
                case ReadingProcessOutcome.Processed:
                case ReadingProcessOutcome.DuplicateSkipped:
                    await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
                    break;
                case ReadingProcessOutcome.InvalidSensor:
                    await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: false);
                    break;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: true);
        }
        catch (Exception ex)
        {
            var retryCount = RabbitMqHeaders.GetRetryCount(eventArgs.BasicProperties?.Headers);
            var maxRetries = Math.Max(0, _rabbitOptions.MaxConsumerRetryCount);

            if (retryCount >= maxRetries)
            {
                _logger.LogError(
                    ex,
                    "Exhausted {MaxRetries} consumer retries for reading {ReadingId} (Sensor={SensorId}). Routing to DLQ.",
                    maxRetries,
                    readingEvent.ReadingId,
                    readingEvent.SensorId);
                await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: false);
                return;
            }

            var nextRetry = retryCount + 1;
            var backoffSeconds = Math.Min(10, nextRetry * 2);

            _logger.LogWarning(
                ex,
                "Transient error processing reading {ReadingId} for sensor {SensorId}. Scheduling retry {Retry}/{MaxRetries} in {DelaySeconds}s...",
                readingEvent.ReadingId,
                readingEvent.SensorId,
                nextRetry,
                maxRetries,
                backoffSeconds);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), stoppingToken);
                await _connectionManager.PublishJsonAsync(
                    exchange: RabbitMqTopology.EventsExchange,
                    routingKey: RabbitMqTopology.ReadingReceivedRoutingKey,
                    payload: readingEvent,
                    messageId: readingEvent.ReadingId.ToString(),
                    correlationId: readingEvent.CorrelationId,
                    headers: new Dictionary<string, object?>
                    {
                        [RabbitMqHeaders.RetryCount] = nextRetry
                    },
                    cancellationToken: stoppingToken);

                await channel.BasicAckAsync(eventArgs.DeliveryTag, multiple: false, cancellationToken: stoppingToken);
            }
            catch (Exception retryEx)
            {
                _logger.LogWarning(retryEx, "Failed to republish retry for reading {ReadingId}; requeueing original message.", readingEvent.ReadingId);
                await SafeNackAsync(channel, eventArgs.DeliveryTag, requeue: true);
            }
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
