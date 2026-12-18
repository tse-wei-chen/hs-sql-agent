using Auth.Service.Data;
using Auth.Service.Interfaces;
using Auth.Service.Models;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Attributes;
using HsSqlAgent.Server.Middleware;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace HsSqlAgent.Server.Filters;

/// <summary>
/// Applies HsSqlAgent built-in token/session state checks only to HsSqlAgent controllers.
/// This intentionally replaces the old /api-wide middleware branch so host API endpoints are never
/// subjected to HsSqlAgent's identity/session lifecycle.
/// </summary>
internal sealed class HsSqlAgentBuiltInAuthStateFilter(
    ITokenRevocationService revocationService,
    IAuthContext authContext,
    IAuthRuntimeStateCache? authRuntimeStateCache = null) : IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            return;

        // The OIDC external callback uses its own temporary cookie and is not
        // a browser Admin API call. Keep the existing external handler isolated.
        var scheme = context.Filters.OfType<ExternalLoginAuthorizeAttribute>().Any()
            ? HsSqlAgentAuthenticationSchemes.Bearer
            : BrowserAdminAuthentication.SelectAccessScheme(context.HttpContext);
        var browser = scheme == HsSqlAgentAuthenticationSchemes.BrowserSession;
        if (browser && !BrowserAdminAuthentication.IsAllowed(context.HttpContext.Request))
        {
            context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
            return;
        }

        var authentication = await context.HttpContext.AuthenticateAsync(scheme);
        if (!authentication.Succeeded || authentication.Principal is null)
        {
            // No fallback from invalid browser credentials to host identity or API keys.
            if (browser) context.Result = new UnauthorizedResult();
            return;
        }

        context.HttpContext.User = authentication.Principal;

        var allowed = false;
        var gate = new TokenRevocationMiddleware(_ =>
        {
            allowed = true;
            return Task.CompletedTask;
        });

        await gate.ValidatePrincipalAsync(
            context.HttpContext,
            revocationService,
            authContext,
            authRuntimeStateCache);

        if (!allowed)
            context.Result = new EmptyResult();
    }
}
