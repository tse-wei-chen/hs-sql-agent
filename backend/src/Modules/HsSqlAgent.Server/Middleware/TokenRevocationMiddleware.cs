using System.IdentityModel.Tokens.Jwt;
using Auth.Service.Data;
using Auth.Service.Interfaces;
using Auth.Service.Models;
using Auth.Service.Services;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HsSqlAgent.Server.Middleware;

public class TokenRevocationMiddleware(RequestDelegate next)
{
    private readonly RequestDelegate _next = next;

    public async Task InvokeAsync(
        HttpContext context,
        ITokenRevocationService revocationService,
        IAuthContext authContext,
        IAuthRuntimeStateCache? authRuntimeStateCache = null)
    {
        // Built-in identity never relies on the host application's default authentication scheme.
        // Real ASP.NET Core requests have IAuthenticationService in RequestServices; direct middleware
        // unit tests may supply an already-authenticated principal without constructing a service provider.
        if (context.RequestServices?.GetService(typeof(IAuthenticationService)) is IAuthenticationService authenticationService)
        {
            var builtInAuthentication = await authenticationService.AuthenticateAsync(
                context,
                HsSqlAgentAuthenticationSchemes.Bearer);
            if (builtInAuthentication.Succeeded && builtInAuthentication.Principal is not null)
                context.User = builtInAuthentication.Principal;
        }

        await ValidatePrincipalAsync(context, revocationService, authContext, authRuntimeStateCache);
    }

    // The controller-scoped filter has already authenticated the explicit
    // HsSqlAgent scheme. Do not re-authenticate a different scheme here.
    internal async Task ValidatePrincipalAsync(
        HttpContext context,
        ITokenRevocationService revocationService,
        IAuthContext authContext,
        IAuthRuntimeStateCache? authRuntimeStateCache)
    {
        var jti = context.User.FindFirst(JwtRegisteredClaimNames.Jti)?.Value;

        if (!string.IsNullOrWhiteSpace(jti) && await revocationService.IsRevokedAsync(jti))
        {
            await WriteAuthFailureAsync(context, "session_revoked", "This session has been revoked.");
            return;
        }

        var tokenType = context.User.FindFirst(JwtRegisteredClaimNames.Typ)?.Value;
        if (context.User.Identity?.IsAuthenticated == true &&
            (string.Equals(tokenType, "access", StringComparison.Ordinal) ||
             string.Equals(tokenType, "refresh", StringComparison.Ordinal)))
        {
            var subject = context.User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
            var versionClaim = context.User.FindFirst(AuthService.SecurityVersionClaim)?.Value;
            var sessionClaim = context.User.FindFirst(AuthService.SessionIdClaim)?.Value;
            if (!int.TryParse(subject, out var memberId) ||
                !int.TryParse(versionClaim, out var tokenSecurityVersion) ||
                !Guid.TryParse(sessionClaim, out var sessionId))
            {
                await WriteAuthFailureAsync(context, "invalid_token", "The authentication token is invalid.");
                return;
            }

            var now = DateTime.UtcNow;
            // The durable session's creation time survives token rotation.
            // The browser cookie scheme has its own expiry/revocation policy.
            var cutoff = context.User.Identity?.AuthenticationType == HsSqlAgentAuthenticationSchemes.BrowserSession ||
                context.User.HasClaim(claim => claim.Type == BrowserAdminAuthentication.MountClaim)
                ? null
                : (context.RequestServices?.GetService(typeof(IOptions<JwtSettings>)) as IOptions<JwtSettings>)
                    ?.Value.BearerSessionNotBeforeUtc?.UtcDateTime;
            if (authRuntimeStateCache is not null)
            {
                var authState = await authRuntimeStateCache.GetOrLoadAsync(
                    authContext,
                    memberId,
                    context.RequestAborted);

                if (authState.IsBarrier)
                {
                    await WriteAuthFailureAsync(context, "session_invalid", "Authentication state is changing. Try again.");
                    return;
                }
                if (!authState.Exists)
                {
                    await WriteAuthFailureAsync(context, "session_invalid", "The account no longer exists.");
                    return;
                }
                if (!authState.IsActive)
                {
                    await WriteAuthFailureAsync(context, "account_disabled", "This account has been disabled.");
                    return;
                }
                if (authState.SecurityVersion != tokenSecurityVersion)
                {
                    await WriteAuthFailureAsync(context, "permissions_changed", "Account permissions changed. Sign in again.");
                    return;
                }
                if (!authState.ActiveSessions.Any(session =>
                        session.Id == sessionId &&
                        session.ExpiresAt > now &&
                        (!cutoff.HasValue || session.CreatedAt >= cutoff.Value)))
                {
                    await WriteAuthFailureAsync(context, "session_expired", "This session expired or was revoked.");
                    return;
                }
            }
            else
            {
                var authState = await authContext.Members
                    .AsNoTracking()
                    .Where(member => member.Id == memberId)
                    .Select(member => new
                    {
                        member.IsActive,
                        member.SecurityVersion,
                        SessionIsActive = member.AuthSessions.Any(session =>
                            session.Id == sessionId &&
                            session.RevokedAt == null &&
                            session.ExpiresAt > now &&
                            (!cutoff.HasValue || session.CreatedAt >= cutoff.Value))
                    })
                    .FirstOrDefaultAsync(context.RequestAborted);

                if (authState is null)
                {
                    await WriteAuthFailureAsync(context, "session_invalid", "The account no longer exists.");
                    return;
                }
                if (!authState.IsActive)
                {
                    await WriteAuthFailureAsync(context, "account_disabled", "This account has been disabled.");
                    return;
                }
                if (authState.SecurityVersion != tokenSecurityVersion)
                {
                    await WriteAuthFailureAsync(context, "permissions_changed", "Account permissions changed. Sign in again.");
                    return;
                }
                if (!authState.SessionIsActive)
                {
                    await WriteAuthFailureAsync(context, "session_expired", "This session expired or was revoked.");
                    return;
                }
            }

            var prefix = (context.RequestServices?.GetService(typeof(HsSqlAgentRegistrationState)) as HsSqlAgentRegistrationState)?.MountPrefix ?? string.Empty;
            var passwordChangeRequired = context.User.FindFirst(AuthService.PasswordChangeRequiredClaim)?.Value;
            var passwordChangePath = context.Request.Path.Equals(prefix + "/api/auth/account/password", StringComparison.OrdinalIgnoreCase);
            var accountReadPath = HttpMethods.IsGet(context.Request.Method) &&
                                  context.Request.Path.Equals(prefix + "/api/auth/account", StringComparison.OrdinalIgnoreCase);
            var signOutPath = context.Request.Path.Equals(prefix + "/api/auth/sign-out", StringComparison.OrdinalIgnoreCase);
            var mfaPath = context.Request.Path.StartsWithSegments(prefix + "/api/auth/mfa");
            var browserSessionPath = context.User.Identity?.AuthenticationType == HsSqlAgentAuthenticationSchemes.BrowserSession &&
                ((HttpMethods.IsGet(context.Request.Method) &&
                  context.Request.Path.Equals(prefix + "/api/auth/browser/session", StringComparison.OrdinalIgnoreCase)) ||
                 (HttpMethods.IsPost(context.Request.Method) &&
                  context.Request.Path.Equals(prefix + "/api/auth/browser/sign-out", StringComparison.OrdinalIgnoreCase)));
            if (string.Equals(passwordChangeRequired, "true", StringComparison.OrdinalIgnoreCase) &&
                !passwordChangePath && !accountReadPath && !mfaPath && !signOutPath && !browserSessionPath)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    code = "password_change_required",
                    message = "Change your password before continuing."
                }, context.RequestAborted);
                return;
            }

            var mfaEnrollmentRequired = context.User.FindFirst(AuthService.MfaEnrollmentRequiredClaim)?.Value;
            if (string.Equals(mfaEnrollmentRequired, "true", StringComparison.OrdinalIgnoreCase) &&
                !mfaPath && !passwordChangePath && !accountReadPath && !signOutPath && !browserSessionPath)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    code = "mfa_enrollment_required",
                    message = "Set up multi-factor authentication before continuing."
                }, context.RequestAborted);
                return;
            }
        }

        await _next(context);
    }

    private static async Task WriteAuthFailureAsync(HttpContext context, string code, string message)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { code, message }, context.RequestAborted);
    }
}
