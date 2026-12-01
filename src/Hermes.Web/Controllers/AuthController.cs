using Hermes.Infrastructure.Persistence;
using Hermes.Core.Entities;
using Hermes.Core.Constants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Facebook;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using Hermes.Web.Services;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly AppDbContext _dbContext;
    private readonly ILogger<AuthController> _logger;
    private readonly IConfiguration _configuration;
    private readonly UserAccessService _userAccess;

    public AuthController(AppDbContext dbContext, ILogger<AuthController> logger, IConfiguration configuration, UserAccessService userAccess)
    {
        _dbContext = dbContext;
        _logger = logger;
        _configuration = configuration;
        _userAccess = userAccess;
    }

    [HttpGet("google-login")]
    public IActionResult GoogleLogin()
    {
        // Google correlation/state cookie is secure; ensure login flow always starts on HTTPS.
        if (!Request.IsHttps)
        {
            var httpsLoginUrl = $"https://{Request.Host.Host}:5001/api/auth/google-login";
            return Redirect(httpsLoginUrl);
        }

        var googleClientId = _configuration["Authentication:Google:ClientId"];
        if (string.IsNullOrEmpty(googleClientId))
        {
            _logger.LogWarning("Google authentication is not configured.");
            return Redirect("/profile-creation?error=google_not_configured");
        }

        var properties = new AuthenticationProperties
        {
            RedirectUri = Url.Action(nameof(GoogleCallback), "Auth", null, "https")
        };
        return Challenge(properties, GoogleDefaults.AuthenticationScheme);
    }

    [HttpGet("facebook-login")]
    public IActionResult FacebookLogin()
    {
        // Facebook correlation/state cookie is secure; ensure login flow always starts on HTTPS.
        if (!Request.IsHttps)
        {
            var httpsLoginUrl = $"https://{Request.Host.Host}:5001/api/auth/facebook-login";
            return Redirect(httpsLoginUrl);
        }

        var facebookAppId = _configuration["Authentication:Facebook:AppId"]
            ?? _configuration["Authentication:Facebook:ClientId"];
        if (string.IsNullOrEmpty(facebookAppId))
        {
            _logger.LogWarning("Facebook authentication is not configured.");
            return Redirect("/profile-creation?error=facebook_not_configured");
        }

        var properties = new AuthenticationProperties
        {
            RedirectUri = Url.Action(nameof(FacebookCallback), "Auth", null, "https")
        };
        return Challenge(properties, FacebookDefaults.AuthenticationScheme);
    }

    [HttpGet("google-callback")]
    public async Task<IActionResult> GoogleCallback()
    {
        var result = await HttpContext.AuthenticateAsync("NoOp");
        if (!result.Succeeded)
        {
            _logger.LogWarning("Google authentication failed");
            return Redirect("/profile-creation?error=google_auth_failed");
        }

        var claims = result.Principal?.Claims;
        var googleId = claims?.FirstOrDefault(c => c.Type == ClaimTypes.NameIdentifier)?.Value;
        var email = claims?.FirstOrDefault(c => c.Type == ClaimTypes.Email)?.Value ?? string.Empty;
        var name = claims?.FirstOrDefault(c => c.Type == ClaimTypes.Name)?.Value ?? "User";
        var picture = claims?.FirstOrDefault(c => c.Type == "picture")?.Value;

        if (string.IsNullOrEmpty(googleId) || string.IsNullOrEmpty(email))
        {
            return Redirect("/profile-creation?error=missing_google_data");
        }

        // Check if user already exists by GoogleId
        var existingUser = await _dbContext.UserSettings
            .Include(u => u.AgentProfile)
            .FirstOrDefaultAsync(u => u.GoogleId == googleId);

        if (existingUser is not null)
        {
            _logger.LogInformation("Existing Google user logged in: {Email}", email);
            _userAccess.SetSessionCookie(existingUser.UserId);
            return Redirect($"/dashboard?userId={existingUser.UserId}");
        }

        // Auto-create user and agent profile
        var userId = Guid.NewGuid();
        var userSettings = new UserSettings
        {
            UserId = userId,
            Email = email,
            Username = email.Split('@')[0],
            DisplayName = name,
            GoogleId = googleId,
            GoogleProfileImageUrl = picture,
            PasswordHash = string.Empty,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var agentProfile = new AgentProfile
        {
            UserId = userId,
            SoulContent = "You are a helpful job research assistant specializing in finding and analyzing information.",
            CronSchedule = "0 */4 * * *",
            SearchParameters = "",
            OpenRouterApiKey = string.Empty,
            OpenRouterModel = "openai/gpt-4o",
            IsActive = true
        };

        _dbContext.UserSettings.Add(userSettings);
        _dbContext.AgentProfiles.Add(agentProfile);
        await _dbContext.SaveChangesAsync();

                _logger.LogInformation("New Google user auto-registered: {Email}", email);

        _userAccess.SetSessionCookie(userId);

        return Redirect($"/landing?userId={userId}");
    }

    [HttpGet("facebook-callback")]
    public async Task<IActionResult> FacebookCallback()
    {
        var result = await HttpContext.AuthenticateAsync("NoOp");
        if (!result.Succeeded)
        {
            _logger.LogWarning("Facebook authentication failed");
            return Redirect("/profile-creation?error=facebook_auth_failed");
        }

        var claims = result.Principal?.Claims;
        var facebookId = claims?.FirstOrDefault(c => c.Type == ClaimTypes.NameIdentifier)?.Value;
        var email = claims?.FirstOrDefault(c => c.Type == ClaimTypes.Email)?.Value ?? string.Empty;
        var name = claims?.FirstOrDefault(c => c.Type == ClaimTypes.Name)?.Value ?? "User";
        var picture = claims?.FirstOrDefault(c => c.Type == "picture")?.Value
            ?? claims?.FirstOrDefault(c => c.Type == "urn:facebook:picture")?.Value;

        if (string.IsNullOrEmpty(facebookId))
        {
            return Redirect("/profile-creation?error=missing_facebook_data");
        }

        // Check if user already exists by FacebookId
        var existingUser = await _dbContext.UserSettings
            .Include(u => u.AgentProfile)
            .FirstOrDefaultAsync(u => u.FacebookId == facebookId);

        if (existingUser is not null)
        {
            _logger.LogInformation("Existing Facebook user logged in: {Email}", email);
            _userAccess.SetSessionCookie(existingUser.UserId);
            return Redirect($"/dashboard?userId={existingUser.UserId}");
        }

        // Auto-create user and agent profile
        var userId = Guid.NewGuid();
        var resolvedUsername = !string.IsNullOrWhiteSpace(email)
            ? email.Split('@')[0]
            : $"facebook_{facebookId}";
        var userSettings = new UserSettings
        {
            UserId = userId,
            Email = email,
            Username = resolvedUsername,
            DisplayName = name,
            FacebookId = facebookId,
            FacebookProfileImageUrl = picture,
            PasswordHash = string.Empty,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var agentProfile = new AgentProfile
        {
            UserId = userId,
            SoulContent = "You are a helpful job research assistant specializing in finding and analyzing information.",
            CronSchedule = "0 */4 * * *",
            SearchParameters = "",
            OpenRouterApiKey = string.Empty,
            OpenRouterModel = "openai/gpt-4o",
            IsActive = true
        };

        _dbContext.UserSettings.Add(userSettings);
        _dbContext.AgentProfiles.Add(agentProfile);
        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("New Facebook user auto-registered: {Email}", email);

        _userAccess.SetSessionCookie(userId);

        return Redirect($"/landing?userId={userId}");
    }

    [HttpDelete("user/{userId:guid}")]
    public async Task<IActionResult> DeleteUser(Guid userId)
    {
        var (allowed, _) = await _userAccess.CanAccessUserAsync(userId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });

        // Delete workspace files (.md, memory archive, state db)
        var workspacePath = HermesPaths.GetWorkspacePath(userId);
        if (Directory.Exists(workspacePath))
        {
            Directory.Delete(workspacePath, recursive: true);
        }

        // Delete all related data from database
        var jobs = await _dbContext.Jobs.Where(j => j.UserId == userId).ToListAsync();
        _dbContext.Jobs.RemoveRange(jobs);

        var logs = await _dbContext.AgentLogs.Where(l => l.UserId == userId).ToListAsync();
        _dbContext.AgentLogs.RemoveRange(logs);

        var insights = await _dbContext.AgentInsights.Where(i => i.UserId == userId).ToListAsync();
        _dbContext.AgentInsights.RemoveRange(insights);

        var payments = await _dbContext.BillingPayments.Where(p => p.UserId == userId).ToListAsync();
        _dbContext.BillingPayments.RemoveRange(payments);

        var prefs = await _dbContext.JobPreferences.Where(p => p.UserId == userId).ToListAsync();
        _dbContext.JobPreferences.RemoveRange(prefs);

        var profile = await _dbContext.AgentProfiles.FindAsync(userId);
        if (profile is not null)
            _dbContext.AgentProfiles.Remove(profile);

        var user = await _dbContext.UserSettings.FindAsync(userId);
        if (user is not null)
            _dbContext.UserSettings.Remove(user);

        await _dbContext.SaveChangesAsync();

        _logger.LogInformation("User {UserId} completely deleted (profile, jobs, payments, workspace)", userId);

        return Ok(new { ok = true, message = "User and all associated data deleted." });
    }
}
