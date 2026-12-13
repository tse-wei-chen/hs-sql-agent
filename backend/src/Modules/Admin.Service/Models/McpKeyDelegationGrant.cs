using Common.Models;

namespace Admin.Service.Models;

/// <summary>Explicit read-only tool and table ceiling with a per-key fixed rate window.</summary>
public sealed record McpKeyDelegationGrant(string[] Tools, string[] Tables, int PermitLimit, int WindowSeconds)
{
    public bool IsValid() =>
        Tools is { Length: > 0 and <= 4 } && Tools.All(t => t is not null && McpBuiltInTools.DefaultNames.Contains(t)) &&
        Tables is { Length: > 0 and <= 100 } && Tables.All(IsLiteralTable) &&
        PermitLimit is >= 1 and <= 1_000_000 && WindowSeconds is >= 1 and <= 86_400;

    private static bool IsLiteralTable(string? table) =>
        !string.IsNullOrWhiteSpace(table) && table.Length <= 256 && table == table.Trim() &&
        table.Split('.').All(part => part.Length > 0 &&
            part.All(ch => char.IsLetterOrDigit(ch) || ch == '_'));
}

/// <summary>Verified parent authority supplied by the machine admission boundary, never by the child request.</summary>
public sealed record McpKeyDelegationAuthority(int[] DatabaseIds, DateTime ExpiresAt, McpKeyDelegationGrant Grant)
{
    public bool Allows(int? databaseId, string? tools, string? tables, DateTime? expiry,
        McpKeyRateLimitMode mode, int? permits, int? window)
    {
        var now = DateTime.UtcNow;
        if (Grant?.IsValid() != true || DatabaseIds is not { Length: > 0 } ||
            databaseId is not > 0 || !DatabaseIds.Contains(databaseId.Value) ||
            ExpiresAt <= now || expiry is not { } end || end.Kind != DateTimeKind.Utc ||
            end <= now || end > ExpiresAt || mode != McpKeyRateLimitMode.Custom ||
            permits is not > 0 || permits > Grant.PermitLimit || window != Grant.WindowSeconds)
            return false;
        // Never normalize an omitted grant into a wildcard or the four default tools.
        return Subset(tools, Grant.Tools) && Subset(tables, Grant.Tables);
    }

    private static bool Subset(string? csv, string[] allowed)
    {
        var names = csv?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return names is { Length: > 0 } && names.All(name => allowed.Contains(name, StringComparer.OrdinalIgnoreCase));
    }
}
