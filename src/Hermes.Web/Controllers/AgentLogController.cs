namespace Hermes.Web.Controllers;

using Hermes.Infrastructure.Persistence;
using Hermes.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

[ApiController]
[Route("api/[controller]")]
public class AgentLogController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly UserAccessService _userAccess;

    public AgentLogController(AppDbContext db, UserAccessService userAccess)
    {
        _db = db;
        _userAccess = userAccess;
    }

    /// <summary>
    /// Poll the latest agent log messages for the terminal panel.
    /// Returns only messages after the given sinceId (for incremental loading).
    /// </summary>
    [HttpGet("{userId:guid}")]
    public async Task<IActionResult> GetLogs(Guid userId, [FromQuery] int sinceId = 0)
    {
        var (allowed, _) = await _userAccess.CanAccessUserAsync(userId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });
        try
        {
            var logs = await _db.AgentLogs
                .Where(l => l.UserId == userId && l.Id > sinceId)
                .OrderBy(l => l.Timestamp)
                .ThenBy(l => l.Id)
                .Take(50)
                .Select(l => new
                {
                    l.Id,
                    l.Message,
                    l.Level,
                    l.Timestamp
                })
                .ToListAsync();

            return Ok(new { logs, latestId = logs.Count > 0 ? logs.Max(l => l.Id) : sinceId });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Clears the agent log for a user.
    /// </summary>
    [HttpDelete("{userId:guid}")]
    public async Task<IActionResult> ClearLogs(Guid userId)
    {
        var (allowed, _) = await _userAccess.CanAccessUserAsync(userId);
        if (!allowed) return Unauthorized(new { error = "Access denied." });

        try
        {
            var logs = await _db.AgentLogs
                .Where(l => l.UserId == userId)
                .ToListAsync();

            _db.AgentLogs.RemoveRange(logs);
            await _db.SaveChangesAsync();

            return Ok(new { message = "Logs cleared." });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = ex.Message });
        }
    }
}