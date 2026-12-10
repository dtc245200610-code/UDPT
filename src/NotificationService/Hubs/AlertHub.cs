using Microsoft.AspNetCore.SignalR;

namespace NotificationService.Hubs;

public sealed class AlertHub : Hub
{
    private readonly ILogger<AlertHub> _logger;

    public AlertHub(ILogger<AlertHub> logger)
    {
        _logger = logger;
    }

    public override Task OnConnectedAsync()
    {
        _logger.LogInformation("Dashboard client connected to AlertHub: {ConnectionId}", Context.ConnectionId);
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (exception is null)
        {
            _logger.LogInformation("Dashboard client disconnected from AlertHub: {ConnectionId}", Context.ConnectionId);
        }
        else
        {
            _logger.LogWarning(exception, "Dashboard client disconnected with error: {ConnectionId}", Context.ConnectionId);
        }

        return base.OnDisconnectedAsync(exception);
    }

    public Task SubscribeSensor(string sensorId) =>
        Groups.AddToGroupAsync(Context.ConnectionId, sensorId);

    public Task UnsubscribeSensor(string sensorId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, sensorId);
}
