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

        // Explicit refresh-cookie endpoints have their own durable validation.
        // All ordinary protected APIs authenticate Bearer access credentials only.
        if (context.Filters.OfType<BrowserSessionAuthorizeAttribute>().Any())
            return;
        var request = context.HttpContext.Request;
        if (request.Cookies.ContainsKey(BrowserAdminAuthentication.CookieName(BrowserAdminAuthentication.PublicPrefix(context.HttpContext))) &&
            (request.Headers.ContainsKey("Authorization") || request.Headers.ContainsKey("X-API-Key")))
        {
            context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
            return;
        }
        var authentication = await context.HttpContext.AuthenticateAsync(HsSqlAgentAuthenticationSchemes.Bearer);
        if (!authentication.Succeeded || authentication.Principal is null)
        {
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
