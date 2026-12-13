using System.Text;
using Admin.Service.Data.Entites;
using Admin.Service.Models;
using Common.Interfaces;
using Common.Models;
using HsSqlAgent.Server.Middleware;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

namespace HsSqlAgent.Server.Extensions;

public static class HsSqlAgentApplicationExtensions
{
    private const string InitializedKey = "HsSqlAgent.Server.Initialized";
    private const string McpMappedKey = "HsSqlAgent.Server.McpMapped";
    private const string AdminApiPipelineConfiguredKey = "HsSqlAgent.Server.AdminApiPipelineConfigured";
    private const string AdminApiMappedKey = "HsSqlAgent.Server.AdminApiMapped";
    private const string AdminUiMappedKey = "HsSqlAgent.Server.AdminUiMapped";
    private const string MountPathBaseConfiguredKey = "HsSqlAgent.Server.MountPathBaseConfigured";
    private const string LegacySqliteIdentityTransferMigration = "20260627034600_MigrateSuperUsersToAuth";

    /// <summary>
    /// Compatibility preset: initialize the HsSqlAgent store, then mount the current /mcp and /api surfaces
    /// when endpoint routing is available. This standalone-oriented preset maps attribute-routed controllers;
    /// modular host integrations should use UseHsSqlAgentAdminApi() and let the host call MapControllers().
    /// Admin UI remains opt-in through ServeAdminUi().
    /// </summary>
    public static HsSqlAgentBuilder UseHsSqlAgent(this IApplicationBuilder app)
    {
        RequireRootMount(app);
        app.InitializeHsSqlAgent();
        UseHsSqlAgentMcpCore(app);
        UseHsSqlAgentAdminApiCore(app, mapControllers: true);
        return new HsSqlAgentBuilder(app);
    }

    /// <summary>
    /// Applies packaged migrations, loads the runtime security policy, and synchronizes configured bootstrap data.
    /// The built-in identity schema is migrated only when AddHsSqlAgentBuiltInAuth() was selected.
    /// Schema/runtime initialization is idempotent per application pipeline; bootstrap declarations are re-applied on
    /// each explicit initialization so configuration changes retain the existing reconciliation behavior.
    /// </summary>
    public static IApplicationBuilder InitializeHsSqlAgent(this IApplicationBuilder app)
    {
        var firstInitialization = !app.Properties.ContainsKey(InitializedKey);

        using (var scope = app.ApplicationServices.CreateScope())
        {
            var useBuiltInAuth = scope.ServiceProvider
                .GetServices<HsSqlAgentRegisteredFeature>()
                .Any(x => string.Equals(x.Name, "built-in-auth", StringComparison.Ordinal));
            var adminDb = scope.ServiceProvider.GetRequiredService<Admin.Service.Data.AdminContext>();

            if (firstInitialization)
            {
                if (useBuiltInAuth)
                {
                    scope.ServiceProvider.GetRequiredService<Auth.Service.Data.AuthContext>().Database.Migrate();
                }
                else
                {
                    PrepareSqliteAdminHistoryForHostMode(adminDb);
                }

                // Fail before EF changes a v2 Admin Store if it still holds
                // unconsumed or physically ambiguous DML approval requests.
                // The v3 migration repeats this check in the database itself,
                // so direct migrators cannot skip the safety barrier.
                ValidateV3ApprovalDrain(adminDb);
                adminDb.Database.Migrate();

                var securityPolicy = adminDb.SecurityPolicySettings
                    .AsNoTracking()
                    .Single(x => x.Id == Admin.Service.Data.Entites.SecurityPolicySettings.SingletonId);
                scope.ServiceProvider
                    .GetRequiredService<Admin.Service.Interfaces.ISecurityPolicyRuntimeState>()
                    .SetCurrent(Admin.Service.Models.SecurityPolicyModel.FromEntity(securityPolicy));

                app.Properties[InitializedKey] = true;
            }

            var bootstrapOptions = scope.ServiceProvider.GetService<IOptions<BootstrapOptions>>()?.Value;
            if (bootstrapOptions is { Enabled: true })
                SeedBootstrapData(adminDb, scope.ServiceProvider, bootstrapOptions);
        }

        return app;
    }

    private static void ValidateV3ApprovalDrain(Admin.Service.Data.AdminContext adminDb)
    {
        // A fresh installation has no durable-approval table yet. Existing
        // v2 installations do, and must not advance to the v3 admission
        // contract while an approval is resumable or may still be executing.
        var applied = adminDb.Database.GetAppliedMigrations().ToHashSet(StringComparer.Ordinal);
        if (!applied.Contains("20260905130453_AddDurableDmlApprovals") &&
            !applied.Contains("20260905130459_AddDurableDmlApprovalsPostgres"))
            return;

        if (applied.Contains("20261022190000_V3ApprovalDrainGate") ||
            applied.Contains("20261022190000_V3ApprovalDrainGatePostgres"))
            return;

        var outstanding = adminDb.DmlApprovalRequests.AsNoTracking()
            .Where(x => x.Status == "Pending" || x.Status == "Executing")
            .OrderBy(x => x.RequestId)
            .Select(x => x.RequestId)
            .Take(3)
            .ToArray();

        if (outstanding.Length == 0)
            return;

        throw new InvalidOperationException(
            "HsSqlAgent v3 upgrade requires draining v2 DML approvals before migrating the Admin Store. " +
            "Pending/Executing requests still exist (sample request IDs: " +
            string.Join(", ", outstanding) + "). " +
            "Stop all v2 DML workers, resolve or securely reject outstanding approvals, " +
            "and verify physical outcomes before reattempting migration. " +
            "Do not mark an Executing approval failed without independently proving worker quiescence.");
    }

    /// <summary>
    /// Initializes HsSqlAgent and mounts the MCP surface at /mcp, relative to the configured mount prefix, when endpoint routing is available.
    /// </summary>
    public static IApplicationBuilder UseHsSqlAgentMcp(this IApplicationBuilder app)
    {
        app.InitializeHsSqlAgent();
        return UseHsSqlAgentMcpCore(app);
    }

    /// <summary>
    /// Initializes HsSqlAgent and installs only HsSqlAgent-owned administration pipeline behavior.
    /// The host remains responsible for calling MapControllers(), so HsSqlAgent never implicitly enables
    /// unrelated host attribute-routed controllers. Built-in identity state checks are scoped to HsSqlAgent
    /// controllers and host authorization remains host-owned.
    /// </summary>
    public static IApplicationBuilder UseHsSqlAgentAdminApi(this IApplicationBuilder app)
    {
        app.InitializeHsSqlAgent();
        return UseHsSqlAgentAdminApiCore(app, mapControllers: false);
    }

    /// <summary>
    /// Serves the packaged administration SPA at the root or configured mount prefix with built-in identity or explicit host UI opt-in.
    /// A prefixed mount requires the matching relocatable frontend shell.
    /// </summary>
    public static IApplicationBuilder UseHsSqlAgentAdminUi(this IApplicationBuilder app, string rootPath = "wwwroot")
    {
        if (app.Properties.ContainsKey(AdminUiMappedKey)) return app;

        var options = new HsSqlAgentPipelineOptions
        {
            ServeAdminUi = true,
            AdminUiRequestPath = HsSqlAgentHttpPaths.AdminUi,
            AdminUiRootPath = rootPath
        };
        var prefix = MountPrefix(app);
        if (prefix.Length == 0)
        {
            TryServeAdminUi(app, options);
            RegisterAdminUiFallback(app, options);
        }
        else
        {
            RegisterMountedAdminUi(app, options, prefix);
        }
        app.Properties[AdminUiMappedKey] = true;
        return app;
    }

    [Obsolete("MCP is currently mounted at the fixed /mcp contract. Configure a relocatable PathBase only after the frontend/API/MCP mount contract supports it end-to-end.")]
    public static HsSqlAgentBuilder MapMcpEndpoint(this HsSqlAgentBuilder builder, string endpoint)
    {
        RequireRootMount(builder.App);
        RequireFixedEndpoint(endpoint, HsSqlAgentHttpPaths.Mcp, "MCP");
        return builder;
    }

    [Obsolete("The administration API is currently mounted at the fixed /api contract. Custom prefixes are not supported by controller routes yet.")]
    public static HsSqlAgentBuilder MapAdminEndpoint(this HsSqlAgentBuilder builder, string prefix)
    {
        RequireRootMount(builder.App);
        RequireFixedEndpoint(prefix, HsSqlAgentHttpPaths.AdminApi, "administration API");
        return builder;
    }

    public static HsSqlAgentBuilder ServeAdminUi(
        this HsSqlAgentBuilder builder,
        string requestPath = HsSqlAgentHttpPaths.AdminUi,
        string rootPath = "wwwroot")
    {
        RequireRootMount(builder.App);
        RequireFixedEndpoint(requestPath, HsSqlAgentHttpPaths.AdminUi, "administration UI");
        builder.Options.ServeAdminUi = true;
        builder.Options.AdminUiRequestPath = HsSqlAgentHttpPaths.AdminUi;
        builder.Options.AdminUiRootPath = rootPath;
        builder.App.UseHsSqlAgentAdminUi(rootPath);
        return builder;
    }

    private static IApplicationBuilder UseHsSqlAgentMcpCore(IApplicationBuilder app)
    {
        if (app.Properties.ContainsKey(McpMappedKey)) return app;

        RequireConfiguredPathBase(app);
        var mcpPath = MountPrefix(app) + HsSqlAgentHttpPaths.Mcp;
        app.UseWhen(
            context => context.Request.Path.StartsWithSegments(mcpPath),
            branch =>
            {
                branch.Use(async (context, next) =>
                {
                    if (!HsSqlAgentTransport.IsAllowed(context.Request))
                    {
                        context.Response.Headers.CacheControl = "no-store";
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return;
                    }
                    await next(context);
                });
                branch.UseMiddleware<McpRequestMetricsMiddleware>();
                branch.UseMiddleware<McpIpRateLimitMiddleware>();
                branch.UseMiddleware<McpAccessKeyAuthMiddleware>();
                branch.UseMiddleware<McpKeyRateLimitMiddleware>();
                branch.UseMiddleware<McpStringifiedArrayMiddleware>();
            });

        if (app is IEndpointRouteBuilder endpoints)
        {
            endpoints.MapMcp(mcpPath).AllowAnonymous();
            app.Properties[McpMappedKey] = true;
        }

        return app;
    }

    private static IApplicationBuilder UseHsSqlAgentAdminApiCore(IApplicationBuilder app, bool mapControllers)
    {
        if (!app.Properties.ContainsKey(AdminApiPipelineConfiguredKey))
        {
            RequireConfiguredPathBase(app);
            var useBuiltInAuth = app.ApplicationServices
                .GetServices<HsSqlAgentRegisteredFeature>()
                .Any(x => string.Equals(x.Name, "built-in-auth", StringComparison.Ordinal));

            var hostUi = app.ApplicationServices.GetServices<HsSqlAgentRegisteredFeature>()
                .Any(feature => feature.Name == HostAdminUi.Feature);
            if (hostUi)
            {
                var apiPath = MountPrefix(app) + HsSqlAgentHttpPaths.AdminApi;
                app.UseWhen(context => context.Request.Path.StartsWithSegments(apiPath) &&
                    !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
                    !HttpMethods.IsOptions(context.Request.Method),
                    branch => branch.Use(async (context, next) =>
                    {
                        if (!HostAdminUi.IsBrowserRequest(context.Request, requireOrigin: true))
                        {
                            context.Response.StatusCode = StatusCodes.Status403Forbidden;
                            return;
                        }
                        await next(context);
                    }));
            }

            if (useBuiltInAuth)
            {
                app.UseWhen(
                    context => context.Request.Path == MountPrefix(app) + HsSqlAgentHttpPaths.OidcSignInCallback,
                    branch =>
                    {
                        branch.Use(async (context, next) =>
                        {
                            if (!HsSqlAgentTransport.IsAllowed(context.Request))
                            {
                                context.Response.Headers.CacheControl = "no-store";
                                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                                return;
                            }
                            await next(context);
                        });
                        branch.UseMiddleware<HsSqlAgentOidcCallbackMiddleware>();
                    });
            }

            app.Properties[AdminApiPipelineConfiguredKey] = true;
        }

        if (mapControllers &&
            !app.Properties.ContainsKey(AdminApiMappedKey) &&
            app is IEndpointRouteBuilder endpoints)
        {
            endpoints.MapControllers();
            app.Properties[AdminApiMappedKey] = true;
        }

        return app;
    }

    private static void RegisterMountedAdminUi(IApplicationBuilder app, HsSqlAgentPipelineOptions options, string prefix)
    {
        if (app is not IEndpointRouteBuilder endpoints)
            throw new InvalidOperationException("Mounted Admin UI requires ASP.NET Core endpoint routing.");
        var features = app.ApplicationServices.GetServices<HsSqlAgentRegisteredFeature>().Select(feature => feature.Name).ToHashSet(StringComparer.Ordinal);
        var hostUi = features.Contains(HostAdminUi.Feature);
        if ((!features.Contains("built-in-auth") && !hostUi) || !features.Contains("admin-api"))
            throw new InvalidOperationException("Mounted Admin UI requires built-in identity or explicit host UI opt-in and Admin API registration.");
        if (hostUi)
        {
            if (!app.Properties.ContainsKey(AdminApiPipelineConfiguredKey))
                throw new InvalidOperationException("Call UseHsSqlAgentAdminApi before mounting the host Admin UI.");
            // Host middleware establishes the principal; session projection explicitly
            // checks it and invokes the canonical policy for each UI permission.
            endpoints.MapGet(prefix + "/api/host-ui/session", HostAdminUi.SessionAsync).AllowAnonymous();
        }
        var fileProvider = ResolveUiFileProvider(options)
            ?? throw new InvalidOperationException("Packaged Admin UI assets are missing.");
        var index = fileProvider.GetFileInfo("index.html");
        if (!index.Exists)
            throw new InvalidOperationException("Packaged Admin UI index.html is missing.");
        using var reader = new StreamReader(index.CreateReadStream());
        RequireConfiguredPathBase(app);
        var shell = MountedAdminShell.Relocate(reader.ReadToEnd(), ExternalPathBase(app) + prefix, hostUi);
        var documentPolicy = AdminDocumentSecurity.CreatePolicy(shell);

        // Never serve raw generated HTML for a prefixed mount. All SPA routes
        // use the relocated shell, while only known asset surfaces serve files.
        app.UseWhen(context =>
            PathBaseMatches(context, ExternalPathBase(app)) &&
            (context.Request.Path.StartsWithSegments(prefix + "/_nuxt") ||
             context.Request.Path == prefix + "/favicon.svg" ||
             context.Request.Path == prefix + "/hs-background.webp"),
            branch => branch.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = fileProvider,
                RequestPath = prefix
            }));

        endpoints.MapFallback(prefix + "/{*path:nonfile}", async context =>
        {
            if ((!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)) ||
                !PathBaseMatches(context, ExternalPathBase(app)) ||
                context.Request.Path.StartsWithSegments(prefix + HsSqlAgentHttpPaths.AdminApi) ||
                context.Request.Path.StartsWithSegments(prefix + HsSqlAgentHttpPaths.Mcp) ||
                context.Request.Path.StartsWithSegments(prefix + "/_nuxt"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            AdminDocumentSecurity.Apply(context.Response, documentPolicy);
            context.Response.ContentType = "text/html; charset=utf-8";
            await context.Response.WriteAsync(shell, context.RequestAborted);
        }).AllowAnonymous();
    }

    private static void RegisterAdminUiFallback(IApplicationBuilder app, HsSqlAgentPipelineOptions options)
    {
        if (app is not IEndpointRouteBuilder endpoints) return;

        var fileProvider = ResolveUiFileProvider(options);
        if (fileProvider == null) return;

        endpoints.MapFallbackToFile("index.html", new StaticFileOptions
        {
            FileProvider = fileProvider,
            RequestPath = string.Empty,
            OnPrepareResponse = AdminDocumentSecurity.PrepareStaticDocument
        }).AllowAnonymous();
    }

    private static void TryServeAdminUi(IApplicationBuilder app, HsSqlAgentPipelineOptions options)
    {
        var fileProvider = ResolveUiFileProvider(options);
        if (fileProvider == null) return;

        app.UseDefaultFiles(new DefaultFilesOptions
        {
            FileProvider = fileProvider,
            RequestPath = string.Empty
        });

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = fileProvider,
            RequestPath = string.Empty,
            OnPrepareResponse = AdminDocumentSecurity.PrepareStaticDocument
        });
    }

    private static IFileProvider? ResolveUiFileProvider(HsSqlAgentPipelineOptions options)
    {
        var assembly = typeof(HsSqlAgentBuilder).Assembly;
        var baseNamespace = $"{assembly.GetName().Name}.wwwroot";

        if (assembly.GetManifestResourceInfo($"{baseNamespace}.index.html") != null)
            return new EmbeddedFileProvider(assembly, baseNamespace);

        var uiRoot = Path.Combine(AppContext.BaseDirectory, options.AdminUiRootPath);
        if (Directory.Exists(uiRoot))
            return new PhysicalFileProvider(uiRoot);

        return null;
    }

    private static void PrepareSqliteAdminHistoryForHostMode(Admin.Service.Data.AdminContext adminDb)
    {
        if (!string.Equals(
                adminDb.Database.ProviderName,
                "Microsoft.EntityFrameworkCore.Sqlite",
                StringComparison.Ordinal))
            return;

        var pendingMigrations = adminDb.Database.GetPendingMigrations().ToHashSet(StringComparer.Ordinal);
        if (!pendingMigrations.Contains(LegacySqliteIdentityTransferMigration))
            return;

        ThrowIfLegacySqliteUsersWouldBeDiscarded(adminDb);
        adminDb.Database.ExecuteSqlRaw("""
            CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
                "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
                "ProductVersion" TEXT NOT NULL
            );
            """);

        var productVersion = typeof(DbContext).Assembly.GetName().Version?.ToString() ?? "10.0.0";
        adminDb.Database.ExecuteSqlInterpolated($$"""
            INSERT OR IGNORE INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
            VALUES ({{LegacySqliteIdentityTransferMigration}}, {{productVersion}});
            """);
    }

    private static void ThrowIfLegacySqliteUsersWouldBeDiscarded(Admin.Service.Data.AdminContext adminDb)
    {
        var connection = adminDb.Database.GetDbConnection();
        var closeConnection = connection.State != System.Data.ConnectionState.Open;
        if (closeConnection)
            connection.Open();

        try
        {
            using var exists = connection.CreateCommand();
            exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'SuperUsers';";
            if (Convert.ToInt64(exists.ExecuteScalar()) == 0)
                return;

            using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM SuperUsers;";
            if (Convert.ToInt64(count.ExecuteScalar()) > 0)
            {
                throw new InvalidOperationException(
                    "This SQLite admin database still contains legacy HsSqlAgent users. Enable built-in authentication once to migrate those identities before switching to host authorization.");
            }
        }
        finally
        {
            if (closeConnection)
                connection.Close();
        }
    }

    private static string MountPrefix(IApplicationBuilder app) =>
        app.ApplicationServices.GetService<HsSqlAgentRegistrationState>()?.MountPrefix ?? string.Empty;

    private static string ExternalPathBase(IApplicationBuilder app) =>
        app.ApplicationServices.GetService<HsSqlAgentRegistrationState>()?.ExternalPathBase ?? string.Empty;

    private static bool PathBaseMatches(HttpContext context, string expected) =>
        string.Equals(context.Request.PathBase.Value ?? string.Empty, expected, StringComparison.Ordinal);

    private static void RequireConfiguredPathBase(IApplicationBuilder app)
    {
        var prefix = MountPrefix(app);
        if (prefix.Length == 0 || app.Properties.ContainsKey(MountPathBaseConfiguredKey)) return;
        var expected = ExternalPathBase(app);
        // The host owns PathBase restoration. Reserve only the configured mount;
        // unrelated host endpoints are never rewritten or rejected here.
        app.UseWhen(context => context.Request.Path.StartsWithSegments(prefix),
            branch => branch.Use(async (context, next) =>
            {
                if (!PathBaseMatches(context, expected))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await next(context);
            }));
        app.Properties[MountPathBaseConfiguredKey] = true;
    }

    private static void RequireRootMount(IApplicationBuilder app)
    {
        if (MountPrefix(app).Length != 0)
            throw new InvalidOperationException("A prefixed HsSqlAgent host must use the modular Admin API and MCP methods. Use UseHsSqlAgentAdminUi() for the prefixed packaged UI; legacy root mapping is not relocatable.");
    }

    private static void RequireFixedEndpoint(string value, string expected, string surface)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var normalized = NormalizeEndpoint(value);
        if (!string.Equals(normalized, expected, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"HsSqlAgent {surface} is currently fixed at '{expected}'. '{value}' would create a split routing contract and is not supported.");
        }
    }

    private static string NormalizeEndpoint(string value)
    {
        var normalized = value.Trim().Replace('\\', '/');
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        while (normalized.Contains("//", StringComparison.Ordinal))
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        if (normalized.Length > 1) normalized = normalized.TrimEnd('/');
        return normalized;
    }

    private static void SeedBootstrapData(
        Admin.Service.Data.AdminContext adminDb,
        IServiceProvider services,
        BootstrapOptions bootstrapOptions)
    {
        if (bootstrapOptions.Databases.Count == 0) return;

        var cryptoService = services.GetRequiredService<ICryptoService>();
        var mcpKeySettings = services.GetRequiredService<IOptions<McpKeySettings>>().Value;
        var hmacSecret = Encoding.UTF8.GetBytes(mcpKeySettings.HmacSecretKey);

        // Validate secret delivery before changing any bootstrap-managed connection.
        foreach (var database in bootstrapOptions.Databases)
        {
            Common.Services.ConnectionExtraSettings.Validate(database.ExtraSettings, database.Provider);
            foreach (var key in database.McpKeys)
                if (string.IsNullOrWhiteSpace(key.Key) && !adminDb.McpAccessKeys.Any(x => x.BootstrapId == (key.BootstrapId ?? string.Empty).Trim()))
                    throw new InvalidOperationException("New Bootstrap MCP keys require an explicit Key supplied through secure configuration.");
        }

        var databaseIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keyIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dbConfig in bootstrapOptions.Databases)
        {
            if (string.IsNullOrWhiteSpace(dbConfig.BootstrapId) || string.IsNullOrWhiteSpace(dbConfig.Provider))
                throw new InvalidOperationException("Each Bootstrap database requires BootstrapId and Provider.");
            var bootstrapId = dbConfig.BootstrapId.Trim();
            if (!databaseIds.Add(bootstrapId))
                throw new InvalidOperationException($"Duplicate Bootstrap database id '{bootstrapId}'.");
            var dbName = string.IsNullOrWhiteSpace(dbConfig.Name) ? bootstrapId : dbConfig.Name.Trim();
            var dbEntity = adminDb.DbManagement.FirstOrDefault(x => x.BootstrapId == bootstrapId);
            var now = DateTime.UtcNow;
            if (dbEntity == null)
            {
                dbEntity = new DbManagement { BootstrapId = bootstrapId, CreatedAt = now, CreatedBy = "Bootstrap" };
                adminDb.DbManagement.Add(dbEntity);
            }
            var identityChanged = Admin.Service.Models.DbManagementPasswordPolicy.ConnectionIdentityChanged(dbEntity,
                dbConfig.Provider.Trim(), Normalize(dbConfig.Host), Normalize(dbConfig.Port),
                Normalize(dbConfig.Username), Normalize(dbConfig.Database), Normalize(dbConfig.ExtraSettings));
            if (identityChanged && !string.IsNullOrEmpty(dbEntity.PasswordHash) &&
                string.IsNullOrWhiteSpace(dbConfig.Password) &&
                Admin.Service.Models.DbManagementPasswordPolicy.RequiresPassword(dbConfig.Provider.Trim()))
                throw new InvalidOperationException("Bootstrap connection identity changed. Supply its replacement password through secure configuration.");

            dbEntity.Name = dbName;
            dbEntity.SqlProvider = dbConfig.Provider.Trim();
            dbEntity.Host = Normalize(dbConfig.Host);
            dbEntity.Port = Normalize(dbConfig.Port);
            dbEntity.Database = Normalize(dbConfig.Database);
            dbEntity.Username = Normalize(dbConfig.Username);
            Common.Services.ConnectionExtraSettings.Validate(dbConfig.ExtraSettings, dbConfig.Provider);
            dbEntity.ExtraSettings = Normalize(dbConfig.ExtraSettings);
            if (!string.IsNullOrWhiteSpace(dbConfig.Password))
                dbEntity.PasswordHash = cryptoService.EncryptText(dbConfig.Password, "db-password:" + dbEntity.SecretBindingId);
            else if (identityChanged)
                dbEntity.PasswordHash = null;
            dbEntity.UpdatedAt = now;
            dbEntity.UpdatedBy = "Bootstrap";
            adminDb.SaveChanges();

            foreach (var keyConfig in dbConfig.McpKeys)
            {
                if (string.IsNullOrWhiteSpace(keyConfig.BootstrapId))
                    throw new InvalidOperationException($"Each MCP key for Bootstrap database '{bootstrapId}' requires BootstrapId.");
                var keyBootstrapId = keyConfig.BootstrapId.Trim();
                if (!keyIds.Add(keyBootstrapId))
                    throw new InvalidOperationException($"Duplicate Bootstrap MCP key id '{keyBootstrapId}'.");
                var keyEntity = adminDb.McpAccessKeys.FirstOrDefault(x => x.BootstrapId == keyBootstrapId);
                var isNew = keyEntity == null;
                var rawKey = Normalize(keyConfig.Key);
                if (isNew)
                {
                    if (rawKey is null)
                        throw new InvalidOperationException("New Bootstrap MCP keys require an explicit Key supplied through secure configuration.");
                    keyEntity = new McpAccessKey { BootstrapId = keyBootstrapId, CreatedAt = now, CreatedBy = "Bootstrap" };
                    adminDb.McpAccessKeys.Add(keyEntity);
                }
                var managedKey = keyEntity!;
                if (rawKey != null)
                {
                    managedKey.KeyPrefix = rawKey[..Math.Min(8, rawKey.Length)];
                    managedKey.KeyHash = McpAccessKeyCacheKeys.ComputeKeyHash(rawKey, hmacSecret);
                }
                managedKey.Name = string.IsNullOrWhiteSpace(keyConfig.Name) ? keyBootstrapId : keyConfig.Name.Trim();
                managedKey.DbManagementId = dbEntity.Id;
                // Historical bootstrap keys retain their configured grant, including
                // legacy null/wildcard semantics. Only newly provisioned keys gain
                // the explicit read-only default when tool selection is omitted.
                var declaredTools = Normalize(keyConfig.AllowedTools);
                if (isNew)
                    managedKey.AllowedTools = McpBuiltInTools.NormalizeExplicitAllowedTools(declaredTools);
                else if (declaredTools is not null)
                    managedKey.AllowedTools = declaredTools;
                // An omitted grant on subsequent bootstrap runs preserves the
                // stored authorization: legacy wildcard stays legacy, while a
                // newly defaulted key never silently broadens to wildcard.
                managedKey.IsActive = true;
                managedKey.RevokedAt = null;
                managedKey.RevokedBy = null;
            }
            adminDb.SaveChanges();
        }
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

}
