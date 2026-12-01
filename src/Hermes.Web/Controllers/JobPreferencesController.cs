namespace Hermes.Web.Controllers;

using Hermes.Core.Entities;
using Hermes.Infrastructure.Persistence;
using Hermes.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

[ApiController]
[Route("api/[controller]")]
public class JobPreferencesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ILogger<JobPreferencesController> _logger;
    private readonly UserAccessService _userAccess;

    public JobPreferencesController(AppDbContext db, ILogger<JobPreferencesController> logger, UserAccessService userAccess)
    {
        _db = db;
        _logger = logger;
        _userAccess = userAccess;
    }

    [HttpPost]
    public async Task<IActionResult> Save([FromBody] SaveJobPreferencesRequest request)
    {
        if (request.UserId == Guid.Empty)
            return BadRequest(new { error = "UserId is required." });

        var (allowed, _) = await _userAccess.CanAccessUserAsync(request.UserId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });

        var existing = await _db.JobPreferences
            .FirstOrDefaultAsync(j => j.UserId == request.UserId);

        if (existing is not null)
        {
            existing.JobTitle = request.JobTitle ?? string.Empty;
            existing.WorkspaceType = request.WorkspaceType ?? "remote";
            existing.Countries = string.Join(",", request.Countries ?? new List<string>());
            existing.JobTypes = string.Join(",", request.JobTypes ?? new List<string>());
            existing.SearchMethods = string.Join(",", request.SearchMethods ?? new List<string>());
            existing.UpdatedAt = DateTime.UtcNow;
        }
        else
        {
            var pref = new JobPreferences
            {
                UserId = request.UserId,
                JobTitle = request.JobTitle ?? string.Empty,
                WorkspaceType = request.WorkspaceType ?? "remote",
                Countries = string.Join(",", request.Countries ?? new List<string>()),
                JobTypes = string.Join(",", request.JobTypes ?? new List<string>()),
                SearchMethods = string.Join(",", request.SearchMethods ?? new List<string>()),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            _db.JobPreferences.Add(pref);
        }

        await _db.SaveChangesAsync();

        // Reset the daily Tavily search limit so the next agent search uses Tavily
        var profile = await _db.AgentProfiles.FirstOrDefaultAsync(p => p.UserId == request.UserId);
        if (profile is not null)
        {
            profile.LastTavilySearchUtc = null;
            profile.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();
            _logger.LogInformation("Reset Tavily search limit for user {UserId} due to preference change", request.UserId);
        }

        _logger.LogInformation("Job preferences saved for user {UserId}", request.UserId);
        return Ok(new { ok = true, message = "Preferences saved." });
    }

    [HttpGet("{userId:guid}")]
    public async Task<IActionResult> Get(Guid userId)
    {
        var (allowed, _) = await _userAccess.CanAccessUserAsync(userId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });

        var pref = await _db.JobPreferences
            .FirstOrDefaultAsync(j => j.UserId == userId);

        if (pref is null)
            return Ok(new JobPreferencesVm());

        return Ok(new JobPreferencesVm
        {
            UserId = pref.UserId,
            JobTitle = pref.JobTitle,
            WorkspaceType = pref.WorkspaceType,
            Countries = pref.Countries?
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim())
                .ToList() ?? new(),
            JobTypes = pref.JobTypes?
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim())
                .ToList() ?? new(),
            SearchMethods = pref.SearchMethods?
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim())
                .ToList() ?? new()
        });
    }
}

public record SaveJobPreferencesRequest(
    Guid UserId,
    string? JobTitle,
    string? WorkspaceType,
    List<string>? Countries,
    List<string>? JobTypes,
    List<string>? SearchMethods);

public class JobPreferencesVm
{
    public Guid UserId { get; set; }
    public string JobTitle { get; set; } = string.Empty;
    public string WorkspaceType { get; set; } = "remote";
    public List<string> Countries { get; set; } = new();
    public List<string> JobTypes { get; set; } = new();
    public List<string> SearchMethods { get; set; } = new();
}