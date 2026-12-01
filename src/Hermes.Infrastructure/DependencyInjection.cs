namespace Hermes.Infrastructure;

using Hermes.Core.Interfaces;
using Hermes.Infrastructure.Jobs;
using Hermes.Infrastructure.Persistence;
using Hermes.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

public static class DependencyInjection
{
    public static IServiceCollection AddHermesInfrastructure(
        this IServiceCollection services,
        string connectionString)
    {
        // EF Core
        services.AddDbContext<AppDbContext>(options =>
            options.UseSqlite(connectionString));

        // Repositories
        services.AddScoped(typeof(IRepository<>), typeof(EfRepository<>));
        services.AddScoped<IInsightRepository, InsightRepository>();

        // Services
        services.AddSingleton<FileSystemManager>();
        services.AddSingleton<ProcessRunner>(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<ProcessRunner>>();
            var config = sp.GetRequiredService<IConfiguration>();
            var executablePath = config["Hermes:ExecutablePath"] ?? "hermes";
            return new ProcessRunner(logger, executablePath);
        });
        services.AddHttpClient<OpenRouterClient>(client =>
        {
            client.BaseAddress = new Uri("https://openrouter.ai/api/v1/");
            client.Timeout = TimeSpan.FromSeconds(60);
        });

        services.AddScoped<IAgentOrchestrator, HermesOrchestratorService>();
        services.AddScoped<IAlertService, AlertService>();
        services.AddHttpClient<ITavilySearchService, TavilySearchService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<IBillingService, StripeBillingService>();
        services.AddScoped<SearchCronJob>();
        services.AddScoped<BillingCronJob>();
        services.AddSingleton<HangfireSchedulerService>();
        services.AddHostedService<HangfireSchedulerHost>();

        // Background services
        services.AddHostedService<WorkspaceCleanupService>();

        return services;
    }
}
