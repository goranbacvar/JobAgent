namespace Hermes.Core.Interfaces;

public interface IAgentNotificationService
{
    Task SendNewInsightAsync(Guid userId, object insight, CancellationToken ct = default);
    Task SendErrorAsync(Guid userId, string message, CancellationToken ct = default);
}
