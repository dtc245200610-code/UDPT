using BuildingBlocks.Messaging;

namespace SensorApi.Messaging;

/// <summary>
/// Warms up RabbitMQ connection and declares exchanges/queues in the background without blocking HTTP startup.
/// </summary>
public sealed class RabbitMqTopologyInitializer : BackgroundService
{
    private readonly IRabbitMqConnectionManager _connectionManager;
    private readonly ILogger<RabbitMqTopologyInitializer> _logger;

    public RabbitMqTopologyInitializer(
        IRabbitMqConnectionManager connectionManager,
        ILogger<RabbitMqTopologyInitializer> logger)
    {
        _connectionManager = connectionManager;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var connection = await _connectionManager.GetConnectionAsync(stoppingToken);
            await using var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
            await RabbitMqTopology.DeclareAllAsync(channel, stoppingToken);
            _logger.LogInformation("RabbitMQ topology declared by SensorApi.");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Background RabbitMQ topology initialization stopped unexpectedly.");
        }
    }
}
