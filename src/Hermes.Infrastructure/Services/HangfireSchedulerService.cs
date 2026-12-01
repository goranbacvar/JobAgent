namespace Hermes.Infrastructure.Services;

using Hermes.Infrastructure.Jobs;
using Hermes.Infrastructure.Persistence;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

public class HangfireSchedulerService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<HangfireSchedulerService> _logger;

    public HangfireSchedulerService(
        IServiceProvider serviceProvider,
        ILogger<HangfireSchedulerService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public async Task SyncAllAgentSchedulesAsync(CancellationToken ct = default)
    {
        RegisterOrUpdateBillingJob();

        using var scope = _serviceProvider.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var activeProfiles = await dbContext.AgentProfiles
            .Where(p => p.IsActive)
            .ToListAsync(ct);

        foreach (var profile in activeProfiles)
        {
            RegisterOrUpdateJob(profile.UserId, profile.CronSchedule);
        }

        _logger.LogInformation("Synced {Count} agent schedules", activeProfiles.Count);
    }

    public void RegisterOrUpdateBillingJob()
    {
        const string billingJobId = "billing-monthly";

        RecurringJob.AddOrUpdate<BillingCronJob>(
            billingJobId,
            job => job.RunMonthlyBilling(),
            Cron.Daily());

        _logger.LogInformation("Registered Hangfire job {JobId} for recurring billing", billingJobId);
    }

    public void RegisterOrUpdateJob(Guid userId, string cronSchedule)
    {
        var jobId = $"agent-{userId}";
        RecurringJob.AddOrUpdate<SearchCronJob>(
            jobId,
            job => job.RunSearchTask(userId),
            cronSchedule);

        _logger.LogInformation("Registered Hangfire job {JobId} with cron '{Cron}'", jobId, cronSchedule);
    }

    public void RemoveJob(Guid userId)
    {
        var jobId = $"agent-{userId}";
        RecurringJob.RemoveIfExists(jobId);
        _logger.LogInformation("Removed Hangfire job {JobId}", jobId);
    }

    public void TriggerJobNow(Guid userId)
    {
        var jobId = $"agent-{userId}";
        RecurringJob.TriggerJob(jobId);
        _logger.LogInformation("Manually triggered job {JobId}", jobId);
    }

    public void TriggerBillingNow()
    {
        const string billingJobId = "billing-monthly";
        RecurringJob.TriggerJob(billingJobId);
        _logger.LogInformation("Manually triggered job {JobId}", billingJobId);
    }
}
