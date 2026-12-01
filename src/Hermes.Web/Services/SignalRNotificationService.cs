namespace Hermes.Web.Services;

using Hermes.Core.Interfaces;
using Hermes.Web.Hubs;
using Microsoft.AspNetCore.SignalR;

public class SignalRNotificationService : IAgentNotificationService
{
    private readonly IHubContext<AgentHub> _hubContext;
    private readonly ILogger<SignalRNotificationService> _logger;

    public SignalRNotificationService(
        IHubContext<AgentHub> hubContext,
        ILogger<SignalRNotificationService> logger)
    {
        _hubContext = hubContext;
        _logger = logger;
    }

    public async Task SendNewInsightAsync(Guid userId, object insight, CancellationToken ct = default)
    {
        await _hubContext.Clients.Group(userId.ToString())
            .SendAsync("NewInsight", insight, ct);
        _logger.LogDebug("Sent NewInsight notification to user {UserId}", userId);
    }

    public async Task SendErrorAsync(Guid userId, string message, CancellationToken ct = default)
    {
        await _hubContext.Clients.Group(userId.ToString())
            .SendAsync("TaskError", new { Message = message }, ct);
        _logger.LogDebug("Sent TaskError notification to user {UserId}", userId);
    }
}
