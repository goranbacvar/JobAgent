namespace Hermes.Infrastructure.Services;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

public class HangfireSchedulerHost : IHostedService
{
    private readonly HangfireSchedulerService _scheduler;
    private readonly ILogger<HangfireSchedulerHost> _logger;

    public HangfireSchedulerHost(
        HangfireSchedulerService scheduler,
        ILogger<HangfireSchedulerHost> logger)
    {
        _scheduler = scheduler;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("HangfireSchedulerHost starting...");
        await _scheduler.SyncAllAgentSchedulesAsync(cancellationToken);
        _logger.LogInformation("HangfireSchedulerHost started");
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("HangfireSchedulerHost stopping");
        return Task.CompletedTask;
    }
}