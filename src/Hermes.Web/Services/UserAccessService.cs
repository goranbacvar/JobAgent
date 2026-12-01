namespace Hermes.Web.Services;

using Hermes.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Validates that the requesting user (identified by the "hermes_user_id" cookie)
/// is either the same as the target userId or has the admin role.
/// </summary>
public class UserAccessService
{
    private readonly AppDbContext _db;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public UserAccessService(AppDbContext db, IHttpContextAccessor httpContextAccessor)
    {
        _db = db;
        _httpContextAccessor = httpContextAccessor;
    }

    /// <summary>
    /// Returns the userId from the auth cookie, or null if not set.
    /// </summary>
    public Guid? GetSessionUserId()
    {
        var ctx = _httpContextAccessor.HttpContext;
        if (ctx?.Request.Cookies.TryGetValue("hermes_user_id", out var userIdStr) == true
            && Guid.TryParse(userIdStr, out var userId))
        {
            return userId;
        }
        return null;
    }

    /// <summary>
    /// Checks whether the session user is allowed to access data for the given targetUserId.
    /// Returns (allowed: bool, isAdmin: bool).
    /// When no auth cookie is present, access is allowed (backward compatibility).
    /// When a cookie exists, it must match targetUserId or the cookie user must be admin.
    /// </summary>
    public async Task<(bool Allowed, bool IsAdmin)> CanAccessUserAsync(Guid targetUserId)
    {
        var sessionUserId = GetSessionUserId();
        if (sessionUserId is null)
            return (true, false); // no cookie → allow (legacy/existing users)

        // Same user — always allowed
        if (sessionUserId.Value == targetUserId)
            return (true, false);

        // Different user — only admins may proceed
        var sessionUser = await _db.UserSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.UserId == sessionUserId.Value);

        if (sessionUser?.Role == "admin")
            return (true, true);

        return (false, false);
    }

    /// <summary>
    /// Checks whether the session user is an admin.
    /// </summary>
    public async Task<bool> IsCurrentUserAdminAsync()
    {
        var sessionUserId = GetSessionUserId();
        if (sessionUserId is null)
            return false;

        var sessionUser = await _db.UserSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.UserId == sessionUserId.Value);

        return sessionUser?.Role == "admin";
    }

    /// <summary>
    /// Sets the auth cookie for a user (call after registration / login).
    /// </summary>
    public void SetSessionCookie(Guid userId)
    {
        var ctx = _httpContextAccessor.HttpContext;
        ctx?.Response.Cookies.Append("hermes_user_id", userId.ToString(), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            IsEssential = true,
            MaxAge = TimeSpan.FromDays(30)
        });
    }

    /// <summary>
    /// Clears the auth cookie (logout).
    /// </summary>
    public void ClearSessionCookie()
    {
        var ctx = _httpContextAccessor.HttpContext;
        ctx?.Response.Cookies.Delete("hermes_user_id");
    }
}
