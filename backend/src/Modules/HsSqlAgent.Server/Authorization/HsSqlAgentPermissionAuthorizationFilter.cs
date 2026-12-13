using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using HsSqlAgent.Server.Services;
using HsSqlAgent.Server.Extensions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace HsSqlAgent.Server.Authorization;

internal sealed class HsSqlAgentPermissionAuthorizationFilter(
    IHsSqlAgentPermissionAuthorizer authorizer,
    IManagementApiKeyService managementKeys,
    IReadOnlyCollection<string> permissions) : IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var httpContext = context.HttpContext;
        if (httpContext.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
            return;

        // The Management API uses an explicit API-key header, not the human JWT Bearer scheme.
        // Reject malformed or mixed credentials; never silently fall back to human authorization.
        if (httpContext.Request.Headers.TryGetValue("X-API-Key", out var apiKeyHeader))
        {
            if (apiKeyHeader.Count != 1
                || string.IsNullOrWhiteSpace(apiKeyHeader[0])
                || !string.IsNullOrEmpty(httpContext.Request.Headers.Authorization.ToString()))
            {
                context.Result = new UnauthorizedResult();
                return;
            }

            var valid = await managementKeys.ValidateAsync(apiKeyHeader[0]!, httpContext.RequestAborted);
            if (valid is null)
            {
                context.Result = new UnauthorizedResult();
                return;
            }
            var allowed = permissions.Any(p => ManagementApiKeyPermissions.IsGrantable(p)
                && valid.Permissions.Contains(p, StringComparer.Ordinal));
            if (!allowed)
            {
                context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
                return;
            }
            var operation = httpContext.GetEndpoint()?.Metadata.GetMetadata<ManagementApiOperationAttribute>();
            var delegationOperation = permissions.Any(ManagementApiKeyService.IsMcpDelegationPermission);
            if (delegationOperation && (operation?.ScopedMcpDelegation != true || valid.GlobalAccess ||
                valid.DatabaseIds.Length == 0 || valid.McpDelegation?.IsValid() != true || valid.ExpiresAt <= DateTime.UtcNow))
            {
                context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
                return;
            }
            if (!valid.GlobalAccess)
            {
                if (valid.DatabaseIds.Length == 0 || operation is null ||
                    !(delegationOperation ? (HttpMethods.IsPost(httpContext.Request.Method) || HttpMethods.IsPut(httpContext.Request.Method)) : operation.ScopedGitOps
                        ? HttpMethods.IsPost(httpContext.Request.Method)
                        : HttpMethods.IsGet(httpContext.Request.Method) &&
                          (operation.DatabaseCollection ||
                           (operation.DatabaseRouteParameter is { } parameter &&
                            httpContext.Request.RouteValues.TryGetValue(parameter, out var routeValue) &&
                            int.TryParse(Convert.ToString(routeValue, System.Globalization.CultureInfo.InvariantCulture), out var databaseId) &&
                            valid.DatabaseIds.Contains(databaseId)))))
                {
                    context.Result = new StatusCodeResult(StatusCodes.Status403Forbidden);
                    return;
                }
                // Request-local validated authority; never trust a client claim/header for scope.
                httpContext.Items[typeof(ValidManagementApiKey)] = valid;
            }
            var identity = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, $"management-api-key:{valid.Id}"),
                new Claim(ClaimTypes.NameIdentifier, $"management-api-key:{valid.Id}"),
                new Claim("hsa_actor_type", "management-api-key")
            ], authenticationType: "HsSqlAgent.ManagementApiKey");
            httpContext.User = new ClaimsPrincipal(identity);
            return;
        }

        if (await authorizer.AuthorizeAsync(httpContext, permissions, httpContext.RequestAborted))
            return;

        var scheme = authorizer.AuthenticationScheme;
        var authenticated = httpContext.User.Identity?.IsAuthenticated == true;
        // Cookie challenge redirects are unsuitable for JSON UI requests.
        // Only change the denial representation, never the authorization decision.
        if (scheme is null && httpContext.Request.Headers[HostAdminUi.Header] == "1" &&
            httpContext.RequestServices.GetServices<HsSqlAgentRegisteredFeature>().Any(feature => feature.Name == HostAdminUi.Feature))
        {
            context.Result = new StatusCodeResult(authenticated ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized);
            return;
        }
        context.Result = authenticated
            ? scheme is null ? new ForbidResult() : new ForbidResult(scheme)
            : scheme is null ? new ChallengeResult() : new ChallengeResult(scheme);
    }
}
