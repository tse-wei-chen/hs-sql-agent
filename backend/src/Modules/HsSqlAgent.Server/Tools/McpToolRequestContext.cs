using Admin.Service.Models;
using Common.Models;

namespace HsSqlAgent.Server.Tools;

// One request-context reader for built-in and published MCP tools.
// Missing authorization entries are distinct from explicitly empty grants.
internal static class McpToolRequestContext
{
    internal static SqlRuntimeConfig ResolveSqlConfig(HttpContext? context)
    {
        if (context is not null)
        {
            var provider = context.Items[McpContextItemKeys.SqlProvider]?.ToString();
            var connectionString = context.Items[McpContextItemKeys.SqlConnectionString]?.ToString();
            if (!string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(connectionString))
                return new SqlRuntimeConfig { Provider = provider, ConnectionString = connectionString };
        }
        return new SqlRuntimeConfig();
    }

    internal static int? ResolveId(HttpContext? context, string key)
        => context?.Items.TryGetValue(key, out var value) == true && value is int id ? id : null;

    internal static void ValidateToolAccess(HttpContext? context, string? toolName, bool requireExplicitGrant = false)
    {
        if (context is null || !context.Items.TryGetValue(McpContextItemKeys.AllowedTools, out var allowedToolsValue))
            throw new UnauthorizedAccessException("MCP tool authorization context is missing.");
        var allowedTools = allowedToolsValue?.ToString();
        if (string.IsNullOrWhiteSpace(allowedTools))
        {
            if (!requireExplicitGrant) return;
            throw new UnauthorizedAccessException(
                $"API key requires explicit permission to use tool: {toolName}");
        }
        if (!allowedTools.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(t => t.Equals(toolName, StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException($"API key does not have permission to use tool: {toolName}");
    }

    internal static HashSet<string>? ResolveTableWhitelist(HttpContext? context)
    {
        if (context is null || !context.Items.TryGetValue(McpContextItemKeys.TableWhitelist, out var whitelistValue))
            throw new UnauthorizedAccessException("MCP table authorization context is missing.");
        var tableWhitelist = whitelistValue?.ToString();
        if (string.IsNullOrWhiteSpace(tableWhitelist)) return null;
        return tableWhitelist.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
