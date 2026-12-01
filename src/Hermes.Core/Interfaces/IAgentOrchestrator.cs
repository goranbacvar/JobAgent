namespace Hermes.Core.Interfaces;

using Hermes.Core.Entities;

public interface IAgentOrchestrator
{
    Task<Guid> RegisterAgentAsync(AgentProfile profile, CancellationToken ct = default);
    Task HydrateWorkspaceAsync(Guid userId, CancellationToken ct = default);
    Task<AgentInsight> ExecuteSearchTaskAsync(Guid userId, CancellationToken ct = default);
    Task DehydrateWorkspaceAsync(Guid userId, CancellationToken ct = default);
    Task<string> ProxyChatAsync(Guid userId, string message, CancellationToken ct = default);
    Task StopAgentAsync(Guid userId, CancellationToken ct = default);
    Task CleanupStaleWorkspacesAsync(TimeSpan maxAge, CancellationToken ct = default);
}
