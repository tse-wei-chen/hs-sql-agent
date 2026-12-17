using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Auth.Service.Data;
using Auth.Service.Services;
using HsSqlAgent.Server.Models;
using Microsoft.EntityFrameworkCore;
using System.Text;
using HsSqlAgent.Server.Extensions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace HsSqlAgent.Server.Authorization;

// Only the built-in HsSqlAgent controller surface selects this credential.
// A browser cookie is never an implicit fallback for an explicit machine credential.
internal static class BrowserAdminAuthentication
{
    internal const string MountClaim = AuthService.BrowserMountClaim;
    internal const string RefreshIdClaim = "hsa_browser_refresh_id";
    internal static readonly object RequestRejected = new();
    internal const string RememberProperty = "hsa_remember";
    internal static string MfaCookieName(string prefix) =>
        "hs-sql-agent.mfa." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix))).ToLowerInvariant();

    internal static string CookieName(string prefix) =>
        "hs-sql-agent.browser.v2." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix))).ToLowerInvariant();

    // Upgrade cleanup: the v1 cookie used the wider /api path and is no longer
    // an accepted credential. Delete only this mount's exact old cookie (and
    // any chunks), never the host's cookies or cookies belonging to other mounts.
    internal static void ClearLegacyCookie(HttpContext context)
    {
        var prefix = PublicPrefix(context);
        var name = "hs-sql-agent.browser." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix))).ToLowerInvariant();
        if (!context.Request.Cookies.ContainsKey(name)) return;
        new ChunkingCookieManager().DeleteCookie(context, name, new CookieOptions
        {
            Path = prefix + "/api",
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict
        });
    }

    internal static string PublicPrefix(HttpContext context)
    {
        var registration = context.RequestServices?.GetService(typeof(HsSqlAgentRegistrationState)) as HsSqlAgentRegistrationState;
        return registration is null ? string.Empty : registration.ExternalPathBase + registration.MountPrefix;
    }

    // The refresh cookie never authenticates an ordinary business API.
    internal static bool IsBrowserAccessRequest(HttpRequest request) =>
        HsSqlAgentTransport.IsAllowed(request) &&
        HostAdminUi.IsBrowserRequest(request, requireOrigin: !HttpMethods.IsGet(request.Method) &&
            !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method)) &&
        !request.Headers.ContainsKey("X-API-Key") &&
        !request.Headers.ContainsKey("X-MCP-Server-Key");

    internal static bool IsBrowserRequest(HttpRequest request, bool requireOrigin) =>
        HsSqlAgentTransport.IsAllowed(request) &&
        HostAdminUi.IsBrowserRequest(request, requireOrigin) &&
        !request.Headers.ContainsKey("Authorization") &&
        !request.Headers.ContainsKey("X-API-Key") &&
        !request.Headers.ContainsKey("X-MCP-Server-Key");

    internal static async Task<bool> ValidateLiveSessionAsync(HttpContext context, ClaimsPrincipal? user,
        string mount, HsSqlAgentBuiltInAuthOptions options, string? currentRefreshId = null)
    {
        if (user is null || user.FindFirstValue(MountClaim) != mount ||
            !int.TryParse(user.FindFirstValue(JwtRegisteredClaimNames.Sub), out var memberId) ||
            !int.TryParse(user.FindFirstValue(AuthService.SecurityVersionClaim), out var securityVersion) ||
            !Guid.TryParse(user.FindFirstValue(AuthService.SessionIdClaim), out var sessionId))
            return false;

        var db = context.RequestServices.GetRequiredService<IAuthContext>();
        var now = DateTime.UtcNow;
        var idleCutoff = now.AddMinutes(-options.BrowserSessionIdleMinutes);
        var currentHash = currentRefreshId is null ? null :
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(currentRefreshId)));
        var updated = await db.AuthSessions.Where(session =>
            session.Id == sessionId && session.MemberId == memberId &&
            (currentHash == null || session.CurrentRefreshTokenHash == currentHash) &&
            session.RevokedAt == null && session.ExpiresAt > now &&
            session.LastUsedAt > idleCutoff &&
            session.Member.IsActive && session.Member.SecurityVersion == securityVersion)
            .ExecuteUpdateAsync(setters => setters.SetProperty(session => session.LastUsedAt,
                session => session.LastUsedAt < now ? now : session.LastUsedAt), context.RequestAborted);
        if (updated == 1) return true;

        // Expiration is terminal even if idle policy is subsequently relaxed.
        await db.AuthSessions.Where(session =>
            session.Id == sessionId && session.MemberId == memberId && session.RevokedAt == null &&
            (session.ExpiresAt <= now || session.LastUsedAt <= idleCutoff))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(session => session.RevokedAt, now)
                .SetProperty(session => session.RevocationReason, "Browser session expired."), context.RequestAborted);
        return false;
    }

    internal static bool IsAllowed(HttpRequest request) =>
        IsBrowserRequest(request, requireOrigin: !HttpMethods.IsGet(request.Method) &&
            !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method));
}
