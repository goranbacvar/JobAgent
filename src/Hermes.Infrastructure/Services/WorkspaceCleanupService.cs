namespace Hermes.Infrastructure.Services;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

public class WorkspaceCleanupService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<WorkspaceCleanupService> _logger;
    private readonly TimeSpan _cleanupInterval = TimeSpan.FromMinutes(30);
    private readonly TimeSpan _maxAge = TimeSpan.FromHours(1);

    public WorkspaceCleanupService(
        IServiceProvider serviceProvider,
        ILogger<WorkspaceCleanupService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("WorkspaceCleanupService started. Interval: {Interval}, MaxAge: {MaxAge}",
            _cleanupInterval, _maxAge);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_cleanupInterval, stoppingToken);

                using var scope = _serviceProvider.CreateScope();
                var fileSystem = scope.ServiceProvider.GetRequiredService<FileSystemManager>();
                await fileSystem.CleanupStaleWorkspacesAsync(_maxAge, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during workspace cleanup");
            }
        }
    }
}
