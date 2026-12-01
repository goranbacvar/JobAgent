namespace Hermes.Web.Controllers;

using Hermes.Infrastructure.Persistence;
using Hermes.Infrastructure.Services;
using Hermes.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

[ApiController]
[Route("api/admin")]
public class AdminController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly HangfireSchedulerService _scheduler;
    private readonly UserAccessService _userAccess;
    private readonly ILogger<AdminController> _logger;

    public AdminController(
        AppDbContext db,
        HangfireSchedulerService scheduler,
        UserAccessService userAccess,
        ILogger<AdminController> logger)
    {
        _db = db;
        _scheduler = scheduler;
        _userAccess = userAccess;
        _logger = logger;
    }

    [HttpGet("stats")]
    public async Task<IActionResult> GetStats([FromQuery] Guid? userId = null)
    {
        var isAdmin = await _userAccess.IsCurrentUserAdminAsync();

        // Fallback: if cookie check failed but userId was provided in query,
        // verify that user has admin role directly (supports users who set
        // Role=admin in the DB without having visited the login flow yet).
        if (!isAdmin && userId.HasValue)
        {
            var user = await _db.UserSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.UserId == userId.Value);
            isAdmin = user?.Role == "admin";
        }

        if (!isAdmin)
            return Unauthorized(new { error = "Admin access required." });

        var now = DateTime.UtcNow;

        // Per-user job counts
        var jobsByUser = await _db.Jobs
            .GroupBy(j => j.UserId)
            .Select(g => new
            {
                UserId = g.Key,
                TotalJobs = g.Count(),
                FoundJobs = g.Count(j => j.Status == "found"),
                AppliedJobs = g.Count(j => j.Status == "applied"),
                InterviewJobs = g.Count(j => j.Status == "interview"),
                OfferJobs = g.Count(j => j.Status == "offer"),
                LastJobFoundAt = g.Max(j => (DateTime?)j.FoundAt),
                FirstJobFoundAt = g.Min(j => (DateTime?)j.FoundAt)
            })
            .ToListAsync();

        // Resolve user display names
        var userIds = jobsByUser.Select(j => j.UserId).ToList();
        var users = await _db.UserSettings
            .Where(u => userIds.Contains(u.UserId))
            .Select(u => new { u.UserId, u.DisplayName, u.Email, u.Role })
            .ToListAsync();

        var userStats = jobsByUser
            .GroupJoin(users, j => j.UserId, u => u.UserId, (j, u) => new
            {
                j.UserId,
                DisplayName = u.FirstOrDefault()?.DisplayName ?? "Unknown",
                Email = u.FirstOrDefault()?.Email ?? "",
                Role = u.FirstOrDefault()?.Role ?? "user",
                j.TotalJobs,
                j.FoundJobs,
                j.AppliedJobs,
                j.InterviewJobs,
                j.OfferJobs,
                j.LastJobFoundAt,
                j.FirstJobFoundAt,
                JobsPerDay = j.FirstJobFoundAt.HasValue && j.TotalJobs > 0
                    ? Math.Round((double)j.TotalJobs / Math.Max(1, (now - j.FirstJobFoundAt.Value).TotalDays), 1)
                    : 0
            })
            .OrderByDescending(s => s.TotalJobs)
            .ToList();

        // Most active user
        var mostActive = userStats.FirstOrDefault();

        // Totals
        var totalUsers = await _db.UserSettings.CountAsync();
        var totalJobs = await _db.Jobs.CountAsync();
        var activeAgents = await _db.AgentProfiles.CountAsync(p => p.IsActive);
        var totalSearches = await _db.AgentInsights.CountAsync();

        // Job trend (last 7 days)
        var sevenDaysAgo = now.AddDays(-7);
        var jobTrend = await _db.Jobs
            .Where(j => j.FoundAt >= sevenDaysAgo)
            .GroupBy(j => j.FoundAt.Date)
            .Select(g => new { Date = g.Key, Count = g.Count() })
            .OrderBy(g => g.Date)
            .ToListAsync();

        // Fill in missing dates
        var trendData = new List<object>();
        for (var d = sevenDaysAgo.Date; d <= now.Date; d = d.AddDays(1))
        {
            var count = jobTrend.FirstOrDefault(t => t.Date == d)?.Count ?? 0;
            trendData.Add(new { date = d.ToString("MMM dd"), count });
        }

        return Ok(new
        {
            overview = new
            {
                totalUsers,
                totalJobs,
                activeAgents,
                totalSearches
            },
            mostActiveUser = mostActive is null ? null : new
            {
                mostActive.DisplayName,
                mostActive.Email,
                mostActive.TotalJobs,
                mostActive.JobsPerDay
            },
            userStats,
            jobTrend = trendData
        });
    }

    [HttpPost("trigger-search/{userId:guid}")]
    public async Task<IActionResult> TriggerSearch(Guid userId, [FromQuery] Guid? authUserId = null)
    {
        var isAdmin = await _userAccess.IsCurrentUserAdminAsync();

        // Fallback: check explicit authUserId query parameter
        if (!isAdmin && authUserId.HasValue)
        {
            var user = await _db.UserSettings
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.UserId == authUserId.Value);
            isAdmin = user?.Role == "admin";
        }

        if (!isAdmin)
            return Unauthorized(new { error = "Admin access required." });

        try
        {
            _scheduler.TriggerJobNow(userId);
            _logger.LogInformation("Admin triggered search for user {UserId}", userId);
            return Ok(new { message = "Search triggered." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Admin trigger search failed for user {UserId}", userId);
            return StatusCode(500, new { error = ex.Message });
        }
    }
}
