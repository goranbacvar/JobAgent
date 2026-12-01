namespace Hermes.Infrastructure.Persistence;

using Hermes.Core.Entities;
using Hermes.Core.Interfaces;
using Microsoft.EntityFrameworkCore;

public class InsightRepository : IInsightRepository
{
    private readonly AppDbContext _context;

    public InsightRepository(AppDbContext context)
    {
        _context = context;
    }

    public async Task<AgentInsight> AddInsightAsync(AgentInsight insight, CancellationToken ct = default)
    {
        _context.AgentInsights.Add(insight);
        await _context.SaveChangesAsync(ct);
        return insight;
    }

    public async Task<IReadOnlyList<AgentInsight>> GetInsightsForUserAsync(
        Guid userId, int skip = 0, int take = 50, CancellationToken ct = default)
    {
        return await _context.AgentInsights
            .AsNoTracking()
            .Where(i => i.UserId == userId)
            .OrderByDescending(i => i.CapturedAt)
            .Skip(skip)
            .Take(take)
            .ToListAsync(ct);
    }

    public async Task<int> GetUnreadCountAsync(Guid userId, CancellationToken ct = default)
    {
        return await _context.AgentInsights
            .CountAsync(i => i.UserId == userId && !i.IsRead, ct);
    }

    public async Task MarkAsReadAsync(int insightId, CancellationToken ct = default)
    {
        var insight = await _context.AgentInsights.FindAsync([insightId], ct);
        if (insight is not null)
        {
            insight.IsRead = true;
            await _context.SaveChangesAsync(ct);
        }
    }
}
