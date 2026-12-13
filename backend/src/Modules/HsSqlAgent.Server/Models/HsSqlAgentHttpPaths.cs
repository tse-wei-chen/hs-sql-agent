namespace HsSqlAgent.Server.Models;

/// <summary>
/// Stable relative HTTP surfaces; modular API and MCP can share an explicit mount prefix.
/// Authorization canonical paths are a separate concept and must not be derived from these routes.
/// </summary>
public static class HsSqlAgentHttpPaths
{
    public const string AdminUi = "/";
    public const string AdminApi = "/api";
    public const string Mcp = "/mcp";
    internal const string OidcSignInCallback = AdminApi + "/auth/oidc/signin";
}
