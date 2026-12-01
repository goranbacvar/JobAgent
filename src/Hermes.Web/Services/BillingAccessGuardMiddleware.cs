namespace Hermes.Web.Services;

using Hermes.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

public class BillingAccessGuardMiddleware
{
    private readonly RequestDelegate _next;

    public BillingAccessGuardMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!ShouldGuard(context.Request))
        {
            await _next(context);
            return;
        }

        var userIdRaw = context.Request.Query["userId"].FirstOrDefault();
        if (!Guid.TryParse(userIdRaw, out var userId))
        {
            context.Response.Redirect("/profile-creation");
            return;
        }

        using var scope = context.RequestServices.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var user = await db.UserSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.UserId == userId);

        if (user is null)
        {
            context.Response.Redirect("/profile-creation");
            return;
        }

        // --- Ownership check ---
        // If the user has a hermes_user_id cookie, verify it matches the target userId
        // (or the cookie user is an admin). When no cookie is present, allow access
        // so existing users who haven't logged in again aren't locked out.
        var cookieUserIdStr = context.Request.Cookies["hermes_user_id"];
        if (Guid.TryParse(cookieUserIdStr, out var cookieUserId))
        {
            if (cookieUserId != userId)
            {
                var cookieUser = await db.UserSettings
                    .AsNoTracking()
                    .FirstOrDefaultAsync(u => u.UserId == cookieUserId);

                if (cookieUser?.Role != "admin")
                {
                    context.Response.Redirect("/profile-creation");
                    return;
                }
            }
        }
        // --- end ownership check ---

        // Admins bypass the billing check
        if (user.Role == "admin")
        {
            await _next(context);
            return;
        }

        var hasSuccessfulPayment = await db.BillingPayments
            .AsNoTracking()
            .AnyAsync(p => p.UserId == userId && p.Status == "succeeded");

        var isPaid = user.BillingEnabled
                     && string.Equals(user.BillingStatus, "active", StringComparison.OrdinalIgnoreCase)
                     && hasSuccessfulPayment;

        if (!isPaid)
        {
            context.Response.Redirect($"/billing-setup?userId={userId}");
            return;
        }

        await _next(context);
    }

    private static bool ShouldGuard(HttpRequest request)
    {
        if (!HttpMethods.IsGet(request.Method))
        {
            return false;
        }

        var path = request.Path.Value ?? string.Empty;

        if (path.StartsWith("/_", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/css/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/js/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/lib/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/hangfire", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/profile-creation", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/landing", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/billing-setup", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/signin-google", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/signin-facebook", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/privacy", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/help", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Guard all other routed pages.
        return true;
    }
}
