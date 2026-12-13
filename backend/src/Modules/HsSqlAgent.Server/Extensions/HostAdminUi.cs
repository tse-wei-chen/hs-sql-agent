using Auth.Service.Authorization;
using HsSqlAgent.Server.Authorization;
using Microsoft.AspNetCore.Http;

namespace HsSqlAgent.Server.Extensions;

internal static class HostAdminUi
{
    internal const string Header = "X-HsSqlAgent-Ui";
    internal const string Feature = "host-admin-ui";

    // UI projection only: never use these grants as an API authorization cache.
    private static readonly (string Path, string[] Actions)[] Catalog =
    [
        (PermissionCanonicalPaths.Overview, ["view"]),
        (PermissionCanonicalPaths.McpKeys, ["view", "create", "edit", "revoke"]),
        (PermissionCanonicalPaths.CustomTools, ["view", "create", "edit", "delete"]),
        (PermissionCanonicalPaths.DbManagement, ["view", "create", "edit", "delete"]),
        (PermissionCanonicalPaths.Audit, ["view", "edit", "export"]),
        (PermissionCanonicalPaths.DbSemantic, ["view", "edit"]),
        (PermissionCanonicalPaths.Security, ["view", "edit"]),
        (PermissionCanonicalPaths.Operability, ["view", "edit"])
    ];

    internal static bool IsBrowserRequest(HttpRequest request, bool requireOrigin)
    {
        if (request.Headers[Header].Count != 1 || request.Headers[Header][0] != "1") return false;
        var origin = request.Headers.Origin;
        if (origin.Count == 0) return !requireOrigin;
        return origin.Count == 1 && string.Equals(origin[0],
            $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase);
    }

    internal static async Task<string[]> ResolvePermissionsAsync(HttpContext context,
        IHsSqlAgentPermissionAuthorizer authorizer, CancellationToken cancellationToken)
    {
        var grants = new List<string>();
        foreach (var (path, actions) in Catalog)
            foreach (var action in actions)
            {
                var permission = path + "." + action;
                if (await authorizer.AuthorizeAsync(context, [permission], cancellationToken))
                    grants.Add(permission);
            }
        return grants.ToArray();
    }

    internal static async Task<IResult> SessionAsync(HttpContext context,
        IHsSqlAgentPermissionAuthorizer authorizer, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!HsSqlAgentTransport.IsAllowed(context.Request) ||
            !IsBrowserRequest(context.Request, requireOrigin: false) ||
            context.Request.Headers.ContainsKey("X-API-Key"))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (context.User.Identity?.IsAuthenticated != true)
            return Results.Unauthorized();
        var permissions = await ResolvePermissionsAsync(context, authorizer, cancellationToken);
        return Results.Json(new
        {
            userName = context.User.Identity.Name ?? "Host user",
            permissions
        });
    }
}
