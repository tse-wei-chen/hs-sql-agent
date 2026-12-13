using System.Security.Cryptography;
using System.Text;
using Admin.Service.Data;
using Admin.Service.Data.Entites;
using Admin.Service.Interfaces;
using Admin.Service.Models;
using Common.Interfaces;
using Common.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Admin.Service.Services;

public class McpAccessKeyService(
    IAdminContext context,
    IOptions<McpKeySettings> mcpKeySettings,
    ICryptoService cryptoService,
    ICacheService cache,
    ISecurityPolicyRuntimeState securityPolicyRuntimeState) : IMcpAccessKeyService
{
    private const int KeyPrefixLength = 8;
    private static readonly TimeSpan RevocationTombstoneExpiry = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CacheBarrierExpiry = TimeSpan.FromMinutes(6);
    private static readonly char[] CorsOriginsSeparators = [',', ';', '\n', '\r'];
    private readonly IAdminContext _context = context;
    private readonly byte[] _hmacSecret = Encoding.UTF8.GetBytes(mcpKeySettings.Value.HmacSecretKey);
    private readonly ICryptoService _cryptoService = cryptoService;
    private readonly ICacheService _cache = cache;
    private readonly ISecurityPolicyRuntimeState _securityPolicyRuntimeState = securityPolicyRuntimeState;

    public Task<McpAccessKeyIssueResult> IssueKeyAsync(
        IssueMcpAccessKeyModel request,
        string? actorId,
        CancellationToken cancellationToken = default)
        => IssueKeyCoreAsync(request, actorId, null, cancellationToken);

    public Task<McpAccessKeyIssueResult> IssueDelegatedKeyAsync(
        IssueMcpAccessKeyModel request,
        string? actorId,
        McpKeyDelegationAuthority authority,
        CancellationToken cancellationToken = default)
        => IssueKeyCoreAsync(request, actorId, authority ?? throw new ArgumentNullException(nameof(authority)), cancellationToken);

    private async Task<McpAccessKeyIssueResult> IssueKeyCoreAsync(
        IssueMcpAccessKeyModel request,
        string? actorId,
        McpKeyDelegationAuthority? authority,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("Key name is required.", nameof(request.Name));
        }
        NormalizeAndValidateRateLimit(request);
        if (authority is not null)
            await RequireDelegatedTargetAsync(authority, request.DbManagementId, request.AllowedTools,
                request.TableWhitelist, request.ExpiresAt, request.RateLimitMode,
                request.PermitLimitOverride, request.WindowSecondsOverride, cancellationToken);
        await ValidateAllowedToolsAsync(request.AllowedTools, request.DbManagementId, cancellationToken);

        var plaintext = GenerateRawKey();
        var entity = CreateEntity(request, plaintext, actorId);

        _context.McpAccessKeys.Add(entity);
        await _context.SaveChangesAsync(cancellationToken);

        return CreateIssueResult(entity, plaintext);
    }

    public async Task<IReadOnlyCollection<McpAccessKeyListItem>> ListKeysAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var items = await _context.McpAccessKeys
            .AsNoTracking()
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new McpAccessKeyListItem
            {
                Id = x.Id,
                Name = x.Name,
                KeyPrefix = x.KeyPrefix,
                IsActive = x.IsActive && !x.RevokedAt.HasValue &&
                    (!x.ExpiresAt.HasValue || x.ExpiresAt > now),
                IsExpired = x.ExpiresAt.HasValue && x.ExpiresAt <= now,
                IsExpiringSoon = x.IsActive && !x.RevokedAt.HasValue &&
                    x.ExpiresAt.HasValue && x.ExpiresAt > now &&
                    x.ExpiresAt <= now.AddDays(7),
                ExpiresAt = x.ExpiresAt,
                LastUsedAt = x.LastUsedAt,
                AllowedTools = x.AllowedTools,
                CorsAllowedOrigins = x.CorsAllowedOrigins,
                SqlProvider = x.SqlProvider,
                DbManagementId = x.DbManagementId,
                TableWhitelist = x.TableWhitelist,
                RateLimitMode = x.RateLimitMode,
                PermitLimitOverride = x.PermitLimitOverride,
                WindowSecondsOverride = x.WindowSecondsOverride,
                CreatedAt = x.CreatedAt,
                IsBootstrapManaged = x.BootstrapId != null
            })
            .ToListAsync(cancellationToken);

        var dbIds = items
            .Where(x => x.DbManagementId.HasValue)
            .Select(x => x.DbManagementId!.Value)
            .Distinct()
            .ToArray();

        if (dbIds.Length > 0)
        {
            var databases = await _context.DbManagement
                .AsNoTracking()
                .Where(x => dbIds.Contains(x.Id))
                .Select(x => new { x.Id, x.Name, x.SqlProvider })
                .ToDictionaryAsync(x => x.Id, cancellationToken);

            foreach (var item in items)
            {
                if (item.DbManagementId.HasValue &&
                    databases.TryGetValue(item.DbManagementId.Value, out var database))
                {
                    item.DbManagementName = database.Name;
                    item.SqlProvider = database.SqlProvider;
                }
            }
        }

        var policy = _securityPolicyRuntimeState.GetCurrent();
        foreach (var item in items)
            ApplyEffectiveRateLimit(item, policy.KeyPermitLimit, policy.KeyWindowSeconds);

        return items;
    }

    public Task<McpAccessKeyListItem?> UpdateKeyAsync(
        int id,
        UpdateMcpAccessKeyRequest request,
        string? actorId,
        CancellationToken cancellationToken = default)
        => UpdateKeyCoreAsync(id, request, actorId, null, cancellationToken);

    public Task<McpAccessKeyListItem?> UpdateDelegatedKeyAsync(
        int id,
        UpdateMcpAccessKeyRequest request,
        string? actorId,
        McpKeyDelegationAuthority authority,
        CancellationToken cancellationToken = default)
        => UpdateKeyCoreAsync(id, request, actorId, authority ?? throw new ArgumentNullException(nameof(authority)), cancellationToken);

    private async Task<McpAccessKeyListItem?> UpdateKeyCoreAsync(
        int id,
        UpdateMcpAccessKeyRequest request,
        string? actorId,
        McpKeyDelegationAuthority? authority,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("Key name is required.", nameof(request.Name));
        NormalizeAndValidateRateLimit(request);

        var entity = await _context.McpAccessKeys.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (authority is not null)
        {
            RequireDelegatedSource(authority, entity);
            if (entity!.DbManagementId != request.DbManagementId)
                throw new UnauthorizedAccessException("Delegated database rebinding is not permitted.");
            await RequireDelegatedTargetAsync(authority, request.DbManagementId, request.AllowedTools,
                request.TableWhitelist, request.ExpiresAt, request.RateLimitMode,
                request.PermitLimitOverride, request.WindowSecondsOverride, cancellationToken);
        }
        if (entity is null)
            return null;
        EnsureNotBootstrapManaged(entity);
        if (entity.RotatedAt.HasValue)
            throw new InvalidOperationException("A rotated predecessor cannot be updated. Revoke it or use its replacement.");
        await ValidateAllowedToolsAsync(request.AllowedTools, request.DbManagementId, cancellationToken);

        entity.Name = request.Name.Trim();
        entity.ExpiresAt = request.ExpiresAt;
        entity.AllowedTools = McpBuiltInTools.NormalizeExplicitAllowedTools(request.AllowedTools);
        entity.CorsAllowedOrigins = NormalizeCorsAllowedOrigins(request.CorsAllowedOrigins);
        entity.DbManagementId = request.DbManagementId;
        entity.TableWhitelist = NormalizeNullable(request.TableWhitelist);
        entity.RateLimitMode = request.RateLimitMode;
        entity.PermitLimitOverride = request.PermitLimitOverride;
        entity.WindowSecondsOverride = request.WindowSecondsOverride;
        await CommitWithValidationBarrierAsync(entity, cancellationToken);

        var now = DateTime.UtcNow;
        var result = new McpAccessKeyListItem
        {
            Id = entity.Id,
            Name = entity.Name,
            KeyPrefix = entity.KeyPrefix,
            IsActive = entity.IsActive && !entity.RevokedAt.HasValue &&
                (!entity.ExpiresAt.HasValue || entity.ExpiresAt > now),
            IsExpired = entity.ExpiresAt.HasValue && entity.ExpiresAt <= now,
            IsExpiringSoon = entity.ExpiresAt.HasValue && entity.ExpiresAt > now &&
                entity.ExpiresAt <= now.AddDays(7),
            ExpiresAt = entity.ExpiresAt,
            LastUsedAt = entity.LastUsedAt,
            AllowedTools = entity.AllowedTools,
            CorsAllowedOrigins = entity.CorsAllowedOrigins,
            SqlProvider = entity.SqlProvider,
            DbManagementId = entity.DbManagementId,
            TableWhitelist = entity.TableWhitelist,
            RateLimitMode = entity.RateLimitMode,
            PermitLimitOverride = entity.PermitLimitOverride,
            WindowSecondsOverride = entity.WindowSecondsOverride,
            CreatedAt = entity.CreatedAt,
            IsBootstrapManaged = entity.BootstrapId != null
        };
        var policy = _securityPolicyRuntimeState.GetCurrent();
        ApplyEffectiveRateLimit(result, policy.KeyPermitLimit, policy.KeyWindowSeconds);
        return result;
    }

    public Task<McpAccessKeyIssueResult?> RotateKeyAsync(
        int id,
        RotateMcpAccessKeyRequest request,
        string? actorId,
        CancellationToken cancellationToken = default)
        => RotateKeyCoreAsync(id, request, actorId, null, cancellationToken);

    public Task<McpAccessKeyIssueResult?> RotateDelegatedKeyAsync(
        int id,
        RotateMcpAccessKeyRequest request,
        string? actorId,
        McpKeyDelegationAuthority authority,
        CancellationToken cancellationToken = default)
        => RotateKeyCoreAsync(id, request, actorId, authority ?? throw new ArgumentNullException(nameof(authority)), cancellationToken);

    private async Task<McpAccessKeyIssueResult?> RotateKeyCoreAsync(
        int id,
        RotateMcpAccessKeyRequest request,
        string? actorId,
        McpKeyDelegationAuthority? authority,
        CancellationToken cancellationToken)
    {
        if (request.GracePeriodMinutes is < 0 or > 1440)
            throw new ArgumentException("GracePeriodMinutes must be between 0 and 1440.");

        var oldKey = await _context.McpAccessKeys.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (authority is not null)
        {
            RequireDelegatedSource(authority, oldKey);
            if (request.GracePeriodMinutes != 0)
                throw new UnauthorizedAccessException("Delegated rotation requires immediate revocation.");
            await RequireDelegatedTargetAsync(authority, oldKey!.DbManagementId, oldKey.AllowedTools,
                oldKey.TableWhitelist, request.ExpiresAt, oldKey.RateLimitMode,
                oldKey.PermitLimitOverride, oldKey.WindowSecondsOverride, cancellationToken);
        }
        if (oldKey is null)
            return null;
        EnsureNotBootstrapManaged(oldKey);
        if (!oldKey.IsActive || oldKey.RevokedAt.HasValue || oldKey.RotatedAt.HasValue ||
            (oldKey.ExpiresAt.HasValue && oldKey.ExpiresAt <= DateTime.UtcNow))
            throw new InvalidOperationException("Only an active key can be rotated.");

        var plaintext = GenerateRawKey();
        var replacement = CreateEntity(new IssueMcpAccessKeyModel
        {
            Name = oldKey.Name,
            ExpiresAt = request.ExpiresAt,
            AllowedTools = oldKey.AllowedTools,
            CorsAllowedOrigins = oldKey.CorsAllowedOrigins,
            DbManagementId = oldKey.DbManagementId,
            TableWhitelist = oldKey.TableWhitelist,
            RateLimitMode = oldKey.RateLimitMode,
            PermitLimitOverride = oldKey.PermitLimitOverride,
            WindowSecondsOverride = oldKey.WindowSecondsOverride
        }, plaintext, actorId, preserveLegacyUnrestrictedGrant: true);
        _context.McpAccessKeys.Add(replacement);
        oldKey.RotatedAt = DateTime.UtcNow;

        if (request.GracePeriodMinutes == 0)
        {
            oldKey.IsActive = false;
            oldKey.RevokedAt = DateTime.UtcNow;
            oldKey.RevokedBy = actorId;
        }
        else
        {
            var graceExpiry = DateTime.UtcNow.AddMinutes(request.GracePeriodMinutes);
            if (!oldKey.ExpiresAt.HasValue || oldKey.ExpiresAt > graceExpiry)
                oldKey.ExpiresAt = graceExpiry;
        }

        if (request.GracePeriodMinutes == 0)
            await CommitWithRevocationTombstoneAsync(oldKey, cancellationToken);
        else
            await CommitWithValidationBarrierAsync(oldKey, cancellationToken);
        return CreateIssueResult(replacement, plaintext);
    }

    public async Task<McpAccessKeyIssueResult?> CloneKeyAsync(
        int id,
        CloneMcpAccessKeyRequest request,
        string? actorId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
            throw new ArgumentException("Key name is required.", nameof(request.Name));

        var source = await _context.McpAccessKeys.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (source is null)
            return null;

        var plaintext = GenerateRawKey();
        var clone = CreateEntity(new IssueMcpAccessKeyModel
        {
            Name = request.Name,
            ExpiresAt = request.ExpiresAt,
            AllowedTools = source.AllowedTools,
            CorsAllowedOrigins = source.CorsAllowedOrigins,
            DbManagementId = source.DbManagementId,
            TableWhitelist = source.TableWhitelist,
            RateLimitMode = source.RateLimitMode,
            PermitLimitOverride = source.PermitLimitOverride,
            WindowSecondsOverride = source.WindowSecondsOverride
        }, plaintext, actorId, preserveLegacyUnrestrictedGrant: true);
        _context.McpAccessKeys.Add(clone);
        await _context.SaveChangesAsync(cancellationToken);
        return CreateIssueResult(clone, plaintext);
    }

    public async Task<bool> RevokeKeyAsync(int id, string? actorId, CancellationToken cancellationToken = default)
    {
        var key = await _context.McpAccessKeys.FirstOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (key is null)
        {
            return false;
        }
        EnsureNotBootstrapManaged(key);

        key.IsActive = false;
        key.RevokedAt = DateTime.UtcNow;
        key.RevokedBy = actorId;

        // Publish the tombstone on the exact validation cache key before committing.
        await CommitWithRevocationTombstoneAsync(key, cancellationToken);
        return true;
    }

    public async Task<McpAccessKeyValidationResult> ValidateAsync(string rawKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
        {
            return new McpAccessKeyValidationResult { IsValid = false, Reason = "Missing key." };
        }

        var key = rawKey.Trim();
        var hash = HashKey(key, _hmacSecret);
        // One authoritative statement reads the credential and its current bound destination.
        var row = await (
            from candidate in _context.McpAccessKeys.AsNoTracking()
            join db in _context.DbManagement.AsNoTracking()
                on candidate.DbManagementId equals (int?)db.Id into databases
            from database in databases.DefaultIfEmpty()
            where candidate.KeyHash == hash && candidate.IsActive && candidate.RevokedAt == null
            select new { Key = candidate, Database = database })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null || !VerifyKey(key, row.Key.KeyHash, _hmacSecret))
            return new McpAccessKeyValidationResult { IsValid = false, Reason = "Key not found." };

        var entity = row.Key;
        if (entity.ExpiresAt.HasValue && entity.ExpiresAt.Value <= DateTime.UtcNow)
            return new McpAccessKeyValidationResult { IsValid = false, Reason = "Key expired." };

        if (entity.DbManagementId.HasValue && row.Database is null)
            return new McpAccessKeyValidationResult { IsValid = false, Reason = "Bound database is unavailable." };

        var databaseConfiguration = row.Database is { } dbConfig
            ? new McpRuntimeDatabaseConfiguration
            {
                SqlProvider = dbConfig.SqlProvider ?? string.Empty,
                Host = dbConfig.Host ?? string.Empty,
                Port = dbConfig.Port ?? string.Empty,
                Username = dbConfig.Username ?? string.Empty,
                SecretBindingId = dbConfig.SecretBindingId,
                PasswordHash = dbConfig.PasswordHash ?? string.Empty,
                Database = dbConfig.Database ?? string.Empty,
                ExtraSettings = dbConfig.ExtraSettings
            }
            : null;

        return new McpAccessKeyValidationResult
        {
            IsValid = true,
            KeyId = entity.Id,
            Name = entity.Name,
            AllowedTools = entity.AllowedTools,
            CorsAllowedOrigins = entity.CorsAllowedOrigins,
            CorsAllowedOriginsSet = ParseCorsAllowedOrigins(entity.CorsAllowedOrigins),
            SqlProvider = databaseConfiguration?.SqlProvider ?? entity.SqlProvider,
            DbManagementId = entity.DbManagementId,
            DatabaseConfiguration = databaseConfiguration,
            TableWhitelist = entity.TableWhitelist,
            ExpiresAt = entity.ExpiresAt,
            RateLimitMode = entity.RateLimitMode,
            PermitLimitOverride = entity.PermitLimitOverride,
            WindowSecondsOverride = entity.WindowSecondsOverride
        };
    }

    public async Task TouchLastUsedAsync(int keyId, CancellationToken cancellationToken = default)
    {
        var entity = await _context.McpAccessKeys.FirstOrDefaultAsync(x => x.Id == keyId, cancellationToken);
        if (entity is null)
        {
            return;
        }

        entity.LastUsedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(cancellationToken);
    }

    private static string HashKey(string rawKey, byte[] hmacSecret)
    {
        return McpAccessKeyCacheKeys.ComputeKeyHash(rawKey, hmacSecret);
    }

    private McpAccessKey CreateEntity(
        IssueMcpAccessKeyModel request,
        string plaintext,
        string? actorId,
        bool preserveLegacyUnrestrictedGrant = false)
    {
        var prefixLength = Math.Min(KeyPrefixLength, plaintext.Length);
        return new McpAccessKey
        {
            Name = request.Name.Trim(),
            KeyPrefix = plaintext[..prefixLength],
            KeyHash = HashKey(plaintext, _hmacSecret),
            ExpiresAt = request.ExpiresAt,
            AllowedTools = preserveLegacyUnrestrictedGrant
                ? NormalizeNullable(request.AllowedTools)
                : McpBuiltInTools.NormalizeExplicitAllowedTools(request.AllowedTools),
            CorsAllowedOrigins = NormalizeCorsAllowedOrigins(request.CorsAllowedOrigins),
            DbManagementId = request.DbManagementId,
            TableWhitelist = NormalizeNullable(request.TableWhitelist),
            RateLimitMode = request.RateLimitMode,
            PermitLimitOverride = request.PermitLimitOverride,
            WindowSecondsOverride = request.WindowSecondsOverride,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = actorId,
            IsActive = true
        };
    }

    private static McpAccessKeyIssueResult CreateIssueResult(McpAccessKey entity, string plaintext)
        => new()
        {
            Id = entity.Id,
            Name = entity.Name,
            KeyPrefix = entity.KeyPrefix,
            PlaintextKey = plaintext,
            ExpiresAt = entity.ExpiresAt,
            AllowedTools = entity.AllowedTools,
            CorsAllowedOrigins = entity.CorsAllowedOrigins,
            SqlProvider = entity.SqlProvider,
            DbManagementId = entity.DbManagementId,
            TableWhitelist = entity.TableWhitelist,
            RateLimitMode = entity.RateLimitMode,
            PermitLimitOverride = entity.PermitLimitOverride,
            WindowSecondsOverride = entity.WindowSecondsOverride
        };

    private static void NormalizeAndValidateRateLimit(IssueMcpAccessKeyModel request)
    {
        (request.PermitLimitOverride, request.WindowSecondsOverride) =
            NormalizeAndValidateRateLimit(request.RateLimitMode, request.PermitLimitOverride, request.WindowSecondsOverride);
    }

    private static void NormalizeAndValidateRateLimit(UpdateMcpAccessKeyRequest request)
    {
        (request.PermitLimitOverride, request.WindowSecondsOverride) =
            NormalizeAndValidateRateLimit(request.RateLimitMode, request.PermitLimitOverride, request.WindowSecondsOverride);
    }

    private static (int? PermitLimit, int? WindowSeconds) NormalizeAndValidateRateLimit(
        McpKeyRateLimitMode mode,
        int? permitLimit,
        int? windowSeconds)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentException("Invalid rate limit mode.");

        if (mode != McpKeyRateLimitMode.Custom)
            return (null, null);

        if (!permitLimit.HasValue || permitLimit is < 1 or > 1_000_000)
            throw new ArgumentException("PermitLimitOverride must be between 1 and 1000000 in Custom mode.");
        if (!windowSeconds.HasValue || windowSeconds is < 1 or > 86_400)
            throw new ArgumentException("WindowSecondsOverride must be between 1 and 86400 in Custom mode.");

        return (permitLimit, windowSeconds);
    }

    private static void ApplyEffectiveRateLimit(
        McpAccessKeyListItem item,
        int defaultPermitLimit,
        int defaultWindowSeconds)
    {
        switch (item.RateLimitMode)
        {
            case McpKeyRateLimitMode.Inherit:
                item.EffectivePermitLimit = defaultPermitLimit;
                item.EffectiveWindowSeconds = defaultWindowSeconds;
                break;
            case McpKeyRateLimitMode.Custom:
                item.EffectivePermitLimit = item.PermitLimitOverride;
                item.EffectiveWindowSeconds = item.WindowSecondsOverride;
                break;
            case McpKeyRateLimitMode.Unlimited:
                item.EffectivePermitLimit = null;
                item.EffectiveWindowSeconds = null;
                break;
        }
    }

    private async Task CommitWithValidationBarrierAsync(
        McpAccessKey entity,
        CancellationToken cancellationToken)
    {
        var cacheKey = McpAccessKeyCacheKeys.ForStoredHash(entity.KeyHash);
        await _cache.SetAsync(
            cacheKey,
            new McpAccessKeyValidationResult
            {
                IsValid = false,
                Reason = "Key configuration is changing."
            },
            CacheBarrierExpiry,
            CancellationToken.None);
        await MarkLegacyChangedAsync(entity.Id);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A stale writer must not remove another writer's denial marker.
            throw new InvalidOperationException("MCP key changed concurrently. Reload its current state.");
        }

        // Keep the legacy changed marker until its TTL expires. A v3 runtime will keep
        // revalidating beyond its five-minute validation-cache lifetime during a rolling upgrade.
        await _cache.RemoveAsync(cacheKey, CancellationToken.None);
    }

    private async Task CommitWithRevocationTombstoneAsync(
        McpAccessKey entity,
        CancellationToken cancellationToken)
    {
        var cacheKey = McpAccessKeyCacheKeys.ForStoredHash(entity.KeyHash);
        await _cache.SetAsync(
            cacheKey,
            new McpAccessKeyValidationResult
            {
                IsValid = false,
                Reason = "Key revoked."
            },
            RevocationTombstoneExpiry,
            CancellationToken.None);
        await MarkLegacyRevokedAsync(entity.Id);

        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // A stale writer must not remove another writer's denial marker.
            throw new InvalidOperationException("MCP key changed concurrently. Reload its current state.");
        }
    }

    private Task MarkLegacyChangedAsync(int keyId)
        => _cache.SetAsync(
            McpAccessKeyCacheKeys.ForChangedKeyId(keyId),
            true,
            CacheBarrierExpiry,
            CancellationToken.None);

    private Task MarkLegacyRevokedAsync(int keyId)
        => _cache.SetAsync(
            McpAccessKeyCacheKeys.ForRevokedKeyId(keyId),
            true,
            RevocationTombstoneExpiry,
            CancellationToken.None);

    private static void RequireDelegatedSource(McpKeyDelegationAuthority authority, McpAccessKey? source)
    {
        // Missing, retired, bootstrap-managed and legacy unbounded rows are indistinguishable
        // to a delegated caller. The tracked row is also the optimistic concurrency predicate.
        if (source is null || !source.IsActive || source.RevokedAt.HasValue ||
            source.RotatedAt.HasValue || source.BootstrapId is not null ||
            !authority.Allows(source.DbManagementId, source.AllowedTools, source.TableWhitelist,
                source.ExpiresAt is { } expiry ? DateTime.SpecifyKind(expiry, DateTimeKind.Utc) : null,
                source.RateLimitMode, source.PermitLimitOverride, source.WindowSecondsOverride))
            throw new UnauthorizedAccessException("MCP delegation denied.");
    }

    private async Task RequireDelegatedTargetAsync(McpKeyDelegationAuthority authority, int? databaseId,
        string? tools, string? tables, DateTime? expiry, McpKeyRateLimitMode mode, int? permits,
        int? window, CancellationToken cancellationToken)
    {
        if (!authority.Allows(databaseId, tools, tables, expiry, mode, permits, window) ||
            !await _context.DbManagement.AsNoTracking().AnyAsync(db => db.Id == databaseId, cancellationToken))
            throw new UnauthorizedAccessException("MCP delegation denied.");
    }

    private static void EnsureNotBootstrapManaged(McpAccessKey entity)
    {
        if (!string.IsNullOrWhiteSpace(entity.BootstrapId))
            throw new InvalidOperationException("Bootstrap-managed MCP keys can only be changed through configuration.");
    }

    private async Task ValidateAllowedToolsAsync(
        string? allowedTools,
        int? dbManagementId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(allowedTools)) return;

        var requested = allowedTools
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var customNames = dbManagementId is > 0
            ? await _context.CustomSqlTools.AsNoTracking()
                .Where(x => x.Status == CustomSqlToolStatuses.Published
                    && x.PublishedRevisionId != null
                    && x.PublishedRevision!.DbManagementId == dbManagementId.Value)
                .Select(x => x.PublishedRevision!.Name)
                .ToListAsync(cancellationToken)
            : [];
        requested.ExceptWith(McpBuiltInTools.Names);
        requested.ExceptWith(customNames);
        if (requested.Count > 0)
            throw new ArgumentException(
                $"AllowedTools contains tools that are not currently published for the selected database: {string.Join(", ", requested.Order())}.",
                nameof(allowedTools));
    }

    private static string? NormalizeNullable(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool VerifyKey(string rawKey, string storedHash, byte[] hmacSecret)
    {
        var expected = HashKey(rawKey, hmacSecret);
        var expectedBytes = Convert.FromBase64String(expected);
        var storedBytes = Convert.FromBase64String(storedHash);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, storedBytes);
    }

    private static string GenerateRawKey()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string? NormalizeCorsAllowedOrigins(string? corsAllowedOrigins)
    {
        if (string.IsNullOrWhiteSpace(corsAllowedOrigins))
        {
            return null;
        }

        var normalized = corsAllowedOrigins
            .Split(CorsOriginsSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeOrigin)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return normalized.Length == 0 ? null : string.Join(',', normalized);
    }

    private static string NormalizeOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var parsed)
            || string.IsNullOrWhiteSpace(parsed.Scheme)
            || string.IsNullOrWhiteSpace(parsed.Host))
        {
            throw new ArgumentException($"Invalid CORS origin: {origin}");
        }

        var portPart = parsed.IsDefaultPort ? string.Empty : $":{parsed.Port}";
        return $"{parsed.Scheme.ToLowerInvariant()}://{parsed.Host.ToLowerInvariant()}{portPart}";
    }

    private static HashSet<string>? ParseCorsAllowedOrigins(string? corsAllowedOrigins)
    {
        if (string.IsNullOrWhiteSpace(corsAllowedOrigins))
        {
            return null;
        }

        return corsAllowedOrigins
            .Split(CorsOriginsSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
