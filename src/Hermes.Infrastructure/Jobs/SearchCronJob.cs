namespace Hermes.Infrastructure.Jobs;

using Hermes.Core.Interfaces;
using Hermes.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

public class SearchCronJob
{
    private readonly IAgentOrchestrator _orchestrator;
    private readonly AppDbContext _dbContext;
    private readonly IAgentNotificationService? _notificationService;
    private readonly ILogger<SearchCronJob> _logger;

    public SearchCronJob(
        IAgentOrchestrator orchestrator,
        AppDbContext dbContext,
        IAgentNotificationService? notificationService,
        ILogger<SearchCronJob> logger)
    {
        _orchestrator = orchestrator;
        _dbContext = dbContext;
        _notificationService = notificationService;
        _logger = logger;
    }

    public async Task RunSearchTask(Guid userId)
    {
        _logger.LogInformation("Cron job triggered for user {UserId}", userId);

        try
        {
            var profile = await _dbContext.AgentProfiles
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.UserId == userId);

            if (profile is null || !profile.IsActive)
            {
                _logger.LogWarning("Skipping cron for {UserId}: profile not found or inactive", userId);
                return;
            }

            var insight = await _orchestrator.ExecuteSearchTaskAsync(userId);

            // Notify via SignalR
            if (_notificationService is not null)
            {
                await _notificationService.SendNewInsightAsync(userId, new
                {
                    insight.Id,
                    insight.Summary,
                    insight.CapturedAt,
                    insight.SearchQuery
                });
            }

            _logger.LogInformation("Cron job completed for user {UserId}, insight #{InsightId}", userId, insight.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Cron job failed for user {UserId}", userId);

            // Update last error
            var profile = await _dbContext.AgentProfiles.FindAsync(userId);
            if (profile is not null)
            {
                profile.LastError = ex.Message;
                await _dbContext.SaveChangesAsync();
            }

            // Notify error via SignalR
            if (_notificationService is not null)
            {
                await _notificationService.SendErrorAsync(userId, ex.Message);
            }
        }
    }
}
