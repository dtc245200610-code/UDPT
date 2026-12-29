using RabbitMQ.Client;

namespace BuildingBlocks.Messaging;

public static class RabbitMqTopology
{
    public const string EventsExchange = "iot.events";
    public const string DeadLetterExchange = "iot.dlx";

    public const string SensorReadingsQueue = "sensor.readings";
    public const string SensorReadingsDlq = "sensor.readings.dlq";
    public const string NotificationReadingsQueue = "notification.readings";
    public const string NotificationAlertsQueue = "notification.alerts";
    public const string AuditAlertsQueue = "audit.alerts";

    public const string ReadingReceivedRoutingKey = "sensor.reading.received";
    public const string ReadingProcessedRoutingKey = "sensor.reading.processed";
    public const string AlertTriggeredRoutingKey = "sensor.alert.triggered";
    public const string ReadingsDlqRoutingKey = "sensor.readings.dlq";

    /// <summary>
    /// Idempotently declares exchanges, durable queues, dead-letter queue, and topic bindings.
    /// </summary>
    public static async Task DeclareAllAsync(IChannel channel, CancellationToken cancellationToken = default)
    {
        await channel.ExchangeDeclareAsync(
            exchange: EventsExchange,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.ExchangeDeclareAsync(
            exchange: DeadLetterExchange,
            type: ExchangeType.Direct,
            durable: true,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: SensorReadingsDlq,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: SensorReadingsDlq,
            exchange: DeadLetterExchange,
            routingKey: ReadingsDlqRoutingKey,
            arguments: null,
            cancellationToken: cancellationToken);

        var readingsQueueArgs = new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = DeadLetterExchange,
            ["x-dead-letter-routing-key"] = ReadingsDlqRoutingKey
        };

        await channel.QueueDeclareAsync(
            queue: SensorReadingsQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: readingsQueueArgs,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: SensorReadingsQueue,
            exchange: EventsExchange,
            routingKey: ReadingReceivedRoutingKey,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: NotificationReadingsQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: NotificationReadingsQueue,
            exchange: EventsExchange,
            routingKey: ReadingProcessedRoutingKey,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: NotificationAlertsQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: NotificationAlertsQueue,
            exchange: EventsExchange,
            routingKey: AlertTriggeredRoutingKey,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(
            queue: AuditAlertsQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null,
            cancellationToken: cancellationToken);

        await channel.QueueBindAsync(
            queue: AuditAlertsQueue,
            exchange: EventsExchange,
            routingKey: AlertTriggeredRoutingKey,
            arguments: null,
            cancellationToken: cancellationToken);
    }
}
