namespace Hermes.Core.Interfaces;

using Hermes.Core.Entities;

public interface IInsightRepository
{
    Task<AgentInsight> AddInsightAsync(AgentInsight insight, CancellationToken ct = default);
    Task<IReadOnlyList<AgentInsight>> GetInsightsForUserAsync(Guid userId, int skip = 0, int take = 50, CancellationToken ct = default);
    Task<int> GetUnreadCountAsync(Guid userId, CancellationToken ct = default);
    Task MarkAsReadAsync(int insightId, CancellationToken ct = default);
}
