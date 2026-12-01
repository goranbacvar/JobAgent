namespace Hermes.Web.Controllers;

using Hermes.Core.Interfaces;
using Hermes.Infrastructure.Persistence;
using Hermes.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Hermes.Core.Entities;
using Hermes.Web.Services;

[ApiController]
[Route("api/[controller]")]
public class AgentProxyController : ControllerBase
{
    private readonly IAgentOrchestrator _orchestrator;
    private readonly HangfireSchedulerService _scheduler;
    private readonly FileSystemManager _fileSystem;
    private readonly AppDbContext _dbContext;
    private readonly IConfiguration _config;
    private readonly IHostEnvironment _hostEnvironment;
    private readonly ILogger<AgentProxyController> _logger;
    private readonly UserAccessService _userAccess;

    public AgentProxyController(
        IAgentOrchestrator orchestrator,
        HangfireSchedulerService scheduler,
        FileSystemManager fileSystem,
        AppDbContext dbContext,
        IConfiguration config,
        IHostEnvironment hostEnvironment,
        ILogger<AgentProxyController> logger,
        UserAccessService userAccess)
    {
        _orchestrator = orchestrator;
        _scheduler = scheduler;
        _fileSystem = fileSystem;
        _dbContext = dbContext;
        _config = config;
        _hostEnvironment = hostEnvironment;
        _logger = logger;
        _userAccess = userAccess;
    }

    [HttpPost("chat")]
    public async Task<IActionResult> Chat([FromBody] ChatRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
            return BadRequest("Message is required.");

        var (allowed, _) = await _userAccess.CanAccessUserAsync(request.UserId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });

        try
        {
            var response = await _orchestrator.ProxyChatAsync(request.UserId, request.Message);
            return Ok(new { response });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Chat proxy failed for user {UserId}", request.UserId);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpPost("search-now")]
    public async Task<IActionResult> SearchNow([FromBody] SearchNowRequest request)
    {
        var (allowed, _) = await _userAccess.CanAccessUserAsync(request.UserId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });

        try
        {
            _scheduler.TriggerJobNow(request.UserId);
            return Ok(new { message = "Search job triggered." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Manual search trigger failed for user {UserId}", request.UserId);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpPost("register")]
    public async Task<IActionResult> RegisterAgent([FromBody] RegisterAgentRequest request)
    {
        try
        {
            // Create profile entity and set OpenRouter config
            // Read API key from orchestrator profile's .env
            var orchestratorEnvPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".hermes", "profiles", "orchestrator", ".env");
            var apiKey = await ResolveOpenRouterApiKeyAsync(orchestratorEnvPath);

            var profile = new Hermes.Core.Entities.AgentProfile
            {
                UserId = request.UserId,
                SoulContent = request.SoulContent ?? "You are a helpful research assistant.",
                CronSchedule = request.CronSchedule ?? "0 */4 * * *",
                SearchParameters = request.SearchParameters ?? "",
                OpenRouterApiKey = apiKey,
                OpenRouterModel = _config["OpenRouter:Model"] ?? "openai/gpt-4o",
                IsActive = true
            };

            // Persist user settings (email, username, password hash, display name)
                        var user = new Hermes.Core.Entities.UserSettings
            {
                UserId = request.UserId,
                Email = request.Email ?? string.Empty,
                Username = request.Username ?? string.Empty,
                DisplayName = request.DisplayName ?? request.Username ?? string.Empty,
                PasswordHash = HashPassword(request.Password ?? string.Empty),
                GoogleId = request.GoogleId,
                GoogleProfileImageUrl = request.GoogleProfileImageUrl,
                            FacebookId = request.FacebookId,
                            FacebookProfileImageUrl = request.FacebookProfileImageUrl,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            // Save user settings
            _dbContext.UserSettings.Add(user);
            await _dbContext.SaveChangesAsync();

            // Register agent profile in database
            await _orchestrator.RegisterAgentAsync(profile);

            // Prepare workspace (creates all necessary files)
            await _fileSystem.PrepareWorkspaceAsync(profile);

            _scheduler.RegisterOrUpdateJob(profile.UserId, profile.CronSchedule);
            _scheduler.TriggerJobNow(profile.UserId);

            // Set auth cookie so the user is recognized on subsequent requests
            _userAccess.SetSessionCookie(profile.UserId);

            return Ok(new { userId = profile.UserId, message = "Agent registered and profile created." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Agent registration failed");
            var detail = ex.InnerException?.Message ?? ex.Message;
            return StatusCode(500, new { error = detail });
        }
    }

    [HttpPost("stop")]
    public async Task<IActionResult> StopAgent([FromBody] StopAgentRequest request)
    {
        var (allowed, _) = await _userAccess.CanAccessUserAsync(request.UserId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });

        try
        {
            await _orchestrator.StopAgentAsync(request.UserId);
            _scheduler.RemoveJob(request.UserId);
            return Ok(new { message = "Agent stopped." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Stop agent failed for user {UserId}", request.UserId);
            return StatusCode(500, new { error = ex.Message });
                    }
                }

                [HttpGet("status/{userId:guid}")]
    public async Task<IActionResult> GetAgentStatus(Guid userId)
    {
        var (allowed, _) = await _userAccess.CanAccessUserAsync(userId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });

        try
        {
            var profile = await _dbContext.AgentProfiles
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.UserId == userId);

            if (profile is null)
                return NotFound(new { error = "Agent profile not found." });

            return Ok(new
            {
                profile.IsActive,
                profile.SearchParameters,
                profile.CronSchedule,
                profile.LastError,
                profile.UpdatedAt
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Get agent status failed for user {UserId}", userId);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    [HttpPost("toggle/{userId:guid}")]
    public async Task<IActionResult> ToggleAgent(Guid userId, [FromBody] ToggleAgentRequest request)
    {
        var (allowed, _) = await _userAccess.CanAccessUserAsync(userId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });

        try
        {
            var profile = await _dbContext.AgentProfiles.FirstOrDefaultAsync<AgentProfile>(p => p.UserId == userId);
            if (profile is null)
                return NotFound(new { error = "Agent profile not found." });

            profile.IsActive = request.Active;
            profile.UpdatedAt = DateTime.UtcNow;
            await _dbContext.SaveChangesAsync();

            if (request.Active)
            {
                _scheduler.RegisterOrUpdateJob(profile.UserId, profile.CronSchedule);
                _scheduler.TriggerJobNow(profile.UserId);
            }
            else
            {
                await _orchestrator.StopAgentAsync(profile.UserId);
                _scheduler.RemoveJob(profile.UserId);
            }

            return Ok(new { isActive = profile.IsActive, message = request.Active ? "Agent started." : "Agent stopped." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Toggle agent failed for user {UserId}", userId);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    private static string HashPassword(string password)
    {
        if (string.IsNullOrEmpty(password))
            return string.Empty;

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        return Convert.ToHexStringLower(bytes);
    }

    private async Task<string> ResolveOpenRouterApiKeyAsync(string orchestratorEnvPath)
    {
        var envApiKey = Environment.GetEnvironmentVariable("OPENROUTER_API_KEY");
        if (!string.IsNullOrWhiteSpace(envApiKey))
        {
            return envApiKey.Trim();
        }

        var configuredApiKey = _config["OpenRouter:ApiKey"];
        if (!string.IsNullOrWhiteSpace(configuredApiKey))
        {
            return configuredApiKey.Trim();
        }

        var appsettingsJsonPath = Path.Combine(_hostEnvironment.ContentRootPath, "appsettings.json");
        if (System.IO.File.Exists(appsettingsJsonPath))
        {
            try
            {
                var appsettingsContent = await System.IO.File.ReadAllTextAsync(appsettingsJsonPath);
                using var doc = JsonDocument.Parse(appsettingsContent);
                if (doc.RootElement.TryGetProperty("OpenRouter", out var openRouterSection)
                    && openRouterSection.TryGetProperty("ApiKey", out var apiKeyElement))
                {
                    var appsettingsApiKey = apiKeyElement.GetString();
                    if (!string.IsNullOrWhiteSpace(appsettingsApiKey))
                    {
                        return appsettingsApiKey.Trim();
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to parse appsettings.json for OpenRouter API key fallback");
            }
        }

        if (System.IO.File.Exists(orchestratorEnvPath))
        {
            var envContent = await System.IO.File.ReadAllTextAsync(orchestratorEnvPath);
            foreach (var line in envContent.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("OPENROUTER_API_KEY="))
                {
                    var key = trimmed["OPENROUTER_API_KEY=".Length..].Trim();
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        return key;
                    }
                }
            }
        }

        return string.Empty;
    }
}

public record ChatRequest(Guid UserId, string Message);
public record SearchNowRequest(Guid UserId);
public record RegisterAgentRequest(
    Guid UserId,
    string? Email,
    string? Username,
    string? Password,
    string? DisplayName,
    string? SoulContent,
    string? CronSchedule,
    string? SearchParameters,
    string? GoogleId,
    string? GoogleProfileImageUrl,
    string? FacebookId,
    string? FacebookProfileImageUrl);
public record StopAgentRequest(Guid UserId);
public record ToggleAgentRequest(bool Active);
