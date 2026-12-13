using Admin.Service.Models;
using Common.Models;

namespace HsSqlAgent.Server.Tools;

public partial class SqlAgentTool
{
    private const string InvalidSqlConfigurationMessage =
        "Invalid database provider or connection configuration.";

    private static bool CheckProviderAndConnectionString(SqlRuntimeConfig sqlConfig, out SqlAgentToolType dbType)
    {
        dbType = default;
        if (string.IsNullOrEmpty(sqlConfig.Provider) || string.IsNullOrEmpty(sqlConfig.ConnectionString)) return false;
        return Enum.TryParse(sqlConfig.Provider, true, out dbType);
    }

    private Task<SqlRuntimeConfig> ResolveSqlConfigAsync()
        => Task.FromResult(McpToolRequestContext.ResolveSqlConfig(_httpContextAccessor.HttpContext));

    private void ValidateToolAccess(string? toolName = null, bool requireExplicitGrant = false)
        => McpToolRequestContext.ValidateToolAccess(_httpContextAccessor.HttpContext, toolName, requireExplicitGrant);

    private int? ResolveDbManagementId()
        => McpToolRequestContext.ResolveId(_httpContextAccessor.HttpContext, McpContextItemKeys.DbManagementId);

    private int? ResolveAccessKeyId()
        => McpToolRequestContext.ResolveId(_httpContextAccessor.HttpContext, McpContextItemKeys.AccessKeyId);

    private HashSet<string>? ResolveTableWhitelist()
        => McpToolRequestContext.ResolveTableWhitelist(_httpContextAccessor.HttpContext);

    private void EnsureTableAllowed(string tableName)
    {
        var whitelist = ResolveTableWhitelist();
        if (whitelist is null or { Count: 0 }) return;
        if (!whitelist.Contains(tableName))
            throw new UnauthorizedAccessException($"API key does not have permission to access table: {tableName}");
    }
}
