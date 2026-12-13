using System.Security.Cryptography;
using System.Text.Json;
using Admin.Service.Data;
using Admin.Service.Data.Entites;
using Admin.Service.Models;
using Microsoft.EntityFrameworkCore;

namespace HsSqlAgent.Server.Services;

/// <summary>Explicit allowlist. Machine keys cannot administer identities, policies, or other Management API keys.</summary>
public static class ManagementApiKeyPermissions
{
    public static readonly IReadOnlyList<string> Grantable =
    [
        "/runtime/custom-tools.view", "/runtime/custom-tools.create",
        "/runtime/custom-tools.edit", "/runtime/custom-tools.delete",
        "/runtime/mcp-keys.view", "/runtime/mcp-keys.create",
        "/runtime/mcp-keys.edit", "/runtime/mcp-keys.revoke",
        "/runtime/db-management.view", "/runtime/db-management.create",
        "/runtime/db-management.edit", "/runtime/db-management.delete",
        "/runtime/db-management/semantic.view", "/runtime/db-management/semantic.edit",
        "/runtime/audit.view", "/runtime/audit.export",
        "/runtime/operability.view"
    ];

    private static readonly HashSet<string> Allowed = new(Grantable, StringComparer.Ordinal);

    public static string[] Validate(IEnumerable<string>? permissions)
    {
        if (permissions is null) throw new ArgumentException("At least one permission is required.");
        var entries = permissions.ToArray();
        if (entries.Length == 0 || entries.Length > Allowed.Count ||
            entries.Any(p => string.IsNullOrEmpty(p) || !Allowed.Contains(p)))
            throw new ArgumentException("Permissions must be explicitly selected from the Management API catalog.");
        return entries.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    public static bool IsGrantable(string permission) => Allowed.Contains(permission);
}

public sealed record ManagementApiKeyRequest(string Name, DateTime ExpiresAt, string[] Permissions)
{
    public bool GlobalAccess { get; init; }
    public int[]? DatabaseIds { get; init; }
    public McpKeyDelegationGrant? McpDelegation { get; init; }
}
public sealed record ManagementApiKeyView(int Id, string Name, string KeyPrefix,
    string[] Permissions, DateTime CreatedAt, DateTime ExpiresAt,
    DateTime? LastUsedAt, DateTime? RevokedAt, string? CreatedBy)
{
    public bool GlobalAccess { get; init; }
    public int[] DatabaseIds { get; init; } = [];
    public bool RequiresReissue { get; init; }
    public McpKeyDelegationGrant? McpDelegation { get; init; }
}
public sealed record IssuedManagementApiKey(ManagementApiKeyView Key, string PlaintextKey);
public sealed record ValidManagementApiKey(int Id, string Name, string[] Permissions)
{
    public bool GlobalAccess { get; init; }
    public int[] DatabaseIds { get; init; } = [];
    public DateTime ExpiresAt { get; init; }
    public McpKeyDelegationGrant? McpDelegation { get; init; }
}

public interface IManagementApiKeyService
{
    Task<IReadOnlyList<ManagementApiKeyView>> ListAsync(CancellationToken cancellationToken);
    Task<IssuedManagementApiKey> IssueAsync(ManagementApiKeyRequest request, string? actor, CancellationToken cancellationToken);
    Task<IssuedManagementApiKey?> RotateAsync(int id, string? actor, CancellationToken cancellationToken);
    Task<bool> RevokeAsync(int id, string? actor, CancellationToken cancellationToken);
    Task<ValidManagementApiKey?> ValidateAsync(string token, CancellationToken cancellationToken);
}

public sealed class ManagementApiKeyService(IAdminContext context) : IManagementApiKeyService
{
    public const string TokenPrefix = "hsa_mgmt_";
    private const int LookupPrefixLength = 20;
    private static readonly TimeSpan MaximumLifetime = TimeSpan.FromDays(365);

    public async Task<IReadOnlyList<ManagementApiKeyView>> ListAsync(CancellationToken cancellationToken)
        => (await context.ManagementApiKeys.AsNoTracking().OrderByDescending(x => x.CreatedAt)
            .ToListAsync(cancellationToken)).Select(ToView).ToArray();

    public async Task<IssuedManagementApiKey> IssueAsync(
        ManagementApiKeyRequest request, string? actor, CancellationToken cancellationToken)
    {
        if (request is null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 100)
            throw new ArgumentException("Key name must have between 1 and 100 characters.");
        var grants = ValidateScope(request.Permissions, request.GlobalAccess, request.DatabaseIds, request.McpDelegation);
        if (!grants.GlobalAccess &&
            await context.DbManagement.CountAsync(db => grants.DatabaseIds.Contains(db.Id), cancellationToken) != grants.DatabaseIds.Length)
            throw new ArgumentException("Every selected database must exist.");
        var now = DateTime.UtcNow;
        var expiration = request.ExpiresAt.ToUniversalTime();
        if (expiration <= now || expiration > now + MaximumLifetime)
            throw new ArgumentException("Expiry must be in the future and within 365 days.");
        var result = Create(request.Name.Trim(), expiration, grants, actor, now);
        context.ManagementApiKeys.Add(result.Entity);
        await context.SaveChangesAsync(cancellationToken);
        return new(ToView(result.Entity), result.RawKey);
    }

    public async Task<IssuedManagementApiKey?> RotateAsync(
        int id, string? actor, CancellationToken cancellationToken)
    {
        var entity = await context.ManagementApiKeys.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (entity is null) return null;
        var now = DateTime.UtcNow;
        if (entity.RevokedAt is not null || entity.ExpiresAt <= now)
            throw new InvalidOperationException("Only active keys can be rotated.");
        var grants = ReadScope(entity.PermissionsJson)
            ?? throw new InvalidOperationException("Management key requires explicit reissue with a valid resource scope.");
        var replacement = Create(entity.Name, entity.ExpiresAt, grants, actor, now);
        entity.RevokedAt = now;
        entity.RevokedBy = actor;
        context.ManagementApiKeys.Add(replacement.Entity);
        // Both changes commit in one SaveChanges transaction. A concurrency
        // conflict rolls back the replacement insert as well as the stale update.
        await CommitLifecycleAsync(cancellationToken);
        return new(ToView(replacement.Entity), replacement.RawKey);
    }

    public async Task<bool> RevokeAsync(int id, string? actor, CancellationToken cancellationToken)
    {
        var entity = await context.ManagementApiKeys.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (entity is null) return false;
        if (entity.RevokedAt is not null) return true;
        entity.RevokedAt = DateTime.UtcNow;
        entity.RevokedBy = actor;
        await CommitLifecycleAsync(cancellationToken);
        return true;
    }

    private async Task CommitLifecycleAsync(CancellationToken cancellationToken)
    {
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new InvalidOperationException("Management key changed concurrently. Reload its current state.", ex);
        }
    }

    public async Task<ValidManagementApiKey?> ValidateAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(token) || !token.StartsWith(TokenPrefix, StringComparison.Ordinal)
            || token.Length != TokenPrefix.Length + 43) return null;

        var prefix = token[..LookupPrefixLength];
        var candidates = await context.ManagementApiKeys
            .AsNoTracking().Where(x => x.KeyPrefix == prefix && x.RevokedAt == null
                && x.ExpiresAt > DateTime.UtcNow).ToListAsync(cancellationToken);
        var suppliedHash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));
        foreach (var item in candidates)
        {
            byte[] expected;
            try { expected = Convert.FromHexString(item.KeyHash); }
            catch (FormatException) { continue; }
            if (!CryptographicOperations.FixedTimeEquals(suppliedHash, expected)) continue;
            var grants = ReadScope(item.PermissionsJson);
            if (grants is null) return null;

            var now = DateTime.UtcNow;
            if (item.ExpiresAt <= now) return null;
            if (item.LastUsedAt is null || item.LastUsedAt < now.AddMinutes(-1))
            {
                var touched = await context.ManagementApiKeys
                    .Where(x => x.Id == item.Id && x.RevokedAt == null && x.ExpiresAt > now)
                    .ExecuteUpdateAsync(x => x.SetProperty(y => y.LastUsedAt,
                        y => y.LastUsedAt == null || y.LastUsedAt < now ? now : y.LastUsedAt), cancellationToken);
                if (touched != 1) return null;
            }

            return new(item.Id, item.Name, grants.Permissions)
            {
                GlobalAccess = grants.GlobalAccess,
                DatabaseIds = grants.DatabaseIds,
                ExpiresAt = item.ExpiresAt,
                McpDelegation = grants.McpDelegation
            };
        }
        return null;
    }

    private static (ManagementApiKey Entity, string RawKey) Create(
        string name, DateTime expiresAt, ManagementGrant grants, string? actor, DateTime now)
    {
        var secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var rawKey = TokenPrefix + secret;
        return (new ManagementApiKey
        {
            Name = name,
            KeyPrefix = rawKey[..LookupPrefixLength],
            KeyHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rawKey))),
            PermissionsJson = JsonSerializer.Serialize(grants),
            CreatedBy = actor,
            CreatedAt = now,
            ExpiresAt = expiresAt
        }, rawKey);
    }

    // Use the existing bounded PermissionsJson column as a versioned grant.
    // Legacy arrays have no resource authority and must be explicitly reissued.
    private sealed record ManagementGrant(int Version, string[] Permissions, bool GlobalAccess, int[] DatabaseIds,
        McpKeyDelegationGrant? McpDelegation = null);

    private static ManagementGrant ValidateScope(IEnumerable<string>? permissions, bool globalAccess, int[]? databaseIds,
        McpKeyDelegationGrant? delegation = null)
    {
        var grants = ManagementApiKeyPermissions.Validate(permissions);
        var ids = databaseIds ?? [];
        if (ids.Length > 100 || ids.Any(id => id <= 0) || globalAccess == (ids.Length > 0))
            throw new ArgumentException("Select either explicit global access or 1–100 database IDs, never both.");
        var hasDelegationPermission = grants.Any(IsMcpDelegationPermission);
        if (delegation is not null && (globalAccess || !hasDelegationPermission || !delegation.IsValid()))
            throw new ArgumentException("MCP delegation requires an explicit bounded grant.");
        if (!globalAccess && grants.Any(grant => grant != "/runtime/db-management.view" &&
                grant != "/runtime/db-management/semantic.view" &&
                grant != "/runtime/custom-tools.view" && grant != "/runtime/custom-tools.edit" &&
                !(delegation is not null && IsMcpDelegationPermission(grant))))
            throw new ArgumentException("Database-scoped permission is not supported by this grant.");
        var result = new ManagementGrant(delegation is null ? 1 : 2, grants, globalAccess,
            ids.Distinct().Order().ToArray(), delegation);
        if (JsonSerializer.Serialize(result).Length > 4000)
            throw new ArgumentException("Management grant exceeds its storage limit.");
        return result;
    }

    internal static bool IsMcpDelegationPermission(string permission)
        => permission is "/runtime/mcp-keys.create" or "/runtime/mcp-keys.edit";

    private static ManagementGrant? ReadScope(string json)
    {
        try
        {
            var grant = JsonSerializer.Deserialize<ManagementGrant>(json);
            if (grant is not { DatabaseIds: not null } ||
                (grant.Version == 1 ? grant.McpDelegation is not null :
                    grant.Version != 2 || grant.McpDelegation is null)) return null;
            return ValidateScope(grant.Permissions, grant.GlobalAccess, grant.DatabaseIds, grant.McpDelegation);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return null; }
    }

    private static ManagementApiKeyView ToView(ManagementApiKey x)
    {
        var grant = ReadScope(x.PermissionsJson);
        string[] permissions = grant?.Permissions ?? [];
        if (grant is null)
        {
            try { permissions = ManagementApiKeyPermissions.Validate(JsonSerializer.Deserialize<string[]>(x.PermissionsJson)); }
            catch (Exception ex) when (ex is JsonException or ArgumentException) { }
        }
        return new(x.Id, x.Name, x.KeyPrefix, permissions,
            x.CreatedAt, x.ExpiresAt, x.LastUsedAt, x.RevokedAt, x.CreatedBy)
        {
            GlobalAccess = grant?.GlobalAccess == true,
            DatabaseIds = grant?.DatabaseIds ?? [],
            McpDelegation = grant?.McpDelegation,
            RequiresReissue = grant is null
        };
    }
}
