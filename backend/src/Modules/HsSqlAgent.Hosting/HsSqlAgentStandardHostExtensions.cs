using HsSqlAgent.Approvals;
using HsSqlAgent.Approvals.Webhook;
using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Middleware;
using HsSqlAgent.Server.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HsSqlAgent.Hosting;

/// <summary>
/// Provides the opinionated first-party HsSqlAgent composition used by the standalone ToolBox/Docker host.
/// Applications that need to replace individual capabilities should reference HsSqlAgent.Server directly instead.
/// </summary>
public static class HsSqlAgentStandardHostExtensions
{
    private const string DmlApprovalProviderKey = "DmlApproval:Provider";
    private const string McpElicitationProvider = "McpElicitation";
    private const string WebhookProvider = "Webhook";
    private const string EmbeddedWebhookSuffix = "/webhooks/approvals";
    private const string EmbeddedWebhookMappedKey = "HsSqlAgent.Hosting.EmbeddedWebhookMapped";

    /// <summary>
    /// Registers the same HsSqlAgent capability composition used by the official standalone host.
    /// Host-owned concerns such as URL binding and logging remain under the caller's ASP.NET Core configuration.
    /// </summary>
    public static WebApplicationBuilder AddHsSqlAgentStandardHost(this WebApplicationBuilder builder)
        => AddHost(builder, null, null, null);

    /// <summary>
    /// Registers the packaged Admin UI, Admin API and MCP under a non-root mount.
    /// A null hostAuthorizationPolicy selects built-in identity; otherwise the
    /// named host policy authorizes canonical permissions using the host session.
    /// The host owns middleware ordering, routing, telemetry and exception handling.
    /// </summary>
    public static WebApplicationBuilder AddHsSqlAgentEmbeddedHost(
        this WebApplicationBuilder builder, string mountPath,
        string? hostAuthorizationPolicy = null, string? externalPathBase = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mountPath);
        if (hostAuthorizationPolicy is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(hostAuthorizationPolicy);
        return AddHost(builder, mountPath, hostAuthorizationPolicy, externalPathBase);
    }

    private static WebApplicationBuilder AddHost(WebApplicationBuilder builder,
        string? mountPath, string? hostAuthorizationPolicy, string? externalPathBase)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.Services.Any(descriptor => descriptor.ServiceType == typeof(HsSqlAgentStandardHostState)))
            throw new InvalidOperationException("HsSqlAgent standard hosting is already registered for this application.");

        if (builder.Services.Any(descriptor => descriptor.ServiceType == typeof(IDmlApprovalProvider)))
        {
            throw new InvalidOperationException(
                "HsSqlAgent standard hosting owns DML approval provider selection. " +
                "Use HsSqlAgent.Server modular registration when composing a custom approval provider.");
        }

        var configuration = builder.Configuration;
        if (!builder.Environment.IsDevelopment()
            && string.IsNullOrWhiteSpace(configuration["Mcp:PublicEndpoint"]))
        {
            throw new InvalidOperationException(
                "Mcp:PublicEndpoint is required outside Development so generated client configuration uses the externally reachable MCP URL.");
        }

        var hs = builder.Services.AddHsSqlAgentCore();
        if (ReadSetting(configuration, "Authentication:AllowLoopbackHttp", false))
            hs.WithLoopbackHttp();
        if (mountPath is not null)
        {
            hs.WithMountPath(mountPath);
            if (externalPathBase is not null)
                hs.WithExternalPathBase(externalPathBase);

            if (!Uri.TryCreate(configuration["Mcp:PublicEndpoint"], UriKind.Absolute, out var endpoint) ||
                endpoint.Scheme is not ("http" or "https") ||
                endpoint.UserInfo.Length != 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 ||
                !string.Equals(endpoint.AbsolutePath, externalPathBase + mountPath + "/mcp", StringComparison.Ordinal))
                throw new InvalidOperationException("Embedded hosting requires Mcp:PublicEndpoint to match its public mount path.");
        }

        hs.AddHsSqlAgentRuntime(options => ConfigureRuntime(options, configuration));

        hs.AddHsSqlAgentAdminStore(options =>
        {
            if (NamedConnectionConfiguration.Bind(configuration, "AdminDatabase", options, admin: true))
                return;
            options.ConnectionString = configuration["AdminDatabase:ConnectionString"]
                ?? configuration["AppConnectionString"]
                ?? throw new InvalidOperationException("Missing AdminDatabase:ConnectionString or AppConnectionString in configuration.");
        });

        if (hostAuthorizationPolicy is not null)
        {
            hs.AddHsSqlAgentHostAuthorization(hostAuthorizationPolicy).AddHsSqlAgentHostAdminUi();
        }
        else
        {
            hs.AddHsSqlAgentBuiltInAuth(options =>
            {
                BindSection(configuration, "JwtSettings", options.Jwt);
                options.AllowLoopbackHttp = ReadSetting(configuration,
                    "Authentication:AllowLoopbackHttp", false);
                options.BrowserSessionIdleMinutes = ReadSetting(configuration,
                    "Authentication:BrowserSessionIdleMinutes", options.BrowserSessionIdleMinutes);
                options.BrowserSessionAbsoluteHours = ReadSetting(configuration,
                    "Authentication:BrowserSessionAbsoluteHours", options.BrowserSessionAbsoluteHours);
                options.BrowserRememberMeDays = ReadSetting(configuration,
                    "Authentication:BrowserRememberMeDays", options.BrowserRememberMeDays);
                options.Jwt.SignInLockoutThreshold = ReadSetting(configuration,
                    "Authentication:LockoutThreshold", options.Jwt.SignInLockoutThreshold);
                options.Jwt.SignInLockoutMinutes = ReadSetting(configuration,
                    "Authentication:LockoutMinutes", options.Jwt.SignInLockoutMinutes);
                BindSection(configuration, "PasswordReset", options.PasswordReset);

                // The binder appends to existing lists. Explicit scopes replace
                // defaults instead of inheriting extra grants from the defaults.
                if (configuration.GetSection("EnterpriseIdentity:Scopes").GetChildren().Any())
                    options.EnterpriseIdentity.Scopes.Clear();
                BindSection(configuration, "EnterpriseIdentity", options.EnterpriseIdentity);
            });
        }

        hs.AddHsSqlAgentMcp(options =>
        {
            BindSection(configuration, "Mcp", options);
            options.HmacSecretKey = configuration["McpKeySettings:HmacSecretKey"] ?? string.Empty;
        });

        var embeddedCallbackPath = mountPath is null ? null : mountPath + EmbeddedWebhookSuffix;
        var approvalProvider = ConfigureDmlApproval(builder.Services, configuration,
            embeddedCallbackPath is null ? null : externalPathBase + embeddedCallbackPath);

        hs.AddHsSqlAgentAdminApi();

        if (mountPath is null)
        {
            hs.AddHsSqlAgentTelemetry(options =>
            {
                BindSection(configuration, "Telemetry", options);
            });

            builder.Services.AddExceptionHandler<GlobalExceptionHandler>();
            builder.Services.AddProblemDetails();
        }

        builder.Services.AddSingleton(new HsSqlAgentStandardHostState(approvalProvider, mountPath is not null,
            approvalProvider == StandardDmlApprovalProvider.Webhook ? embeddedCallbackPath : null));

        return builder;
    }

    /// <summary>
    /// Maps the same HsSqlAgent middleware/endpoints used by the official standalone host.
    /// Call this after mapping any host-owned endpoints that must take precedence over the packaged Admin UI.
    /// </summary>
    public static WebApplication UseHsSqlAgentStandardHost(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var state = app.Services.GetService<HsSqlAgentStandardHostState>()
            ?? throw new InvalidOperationException(
                "HsSqlAgent standard hosting was not registered. Call AddHsSqlAgentStandardHost() before builder.Build().");

        if (state.Embedded)
            throw new InvalidOperationException("Use UseHsSqlAgentEmbeddedHost() for an embedded registration.");

        ValidateApprovalComposition(app.Services, state);

        app.UseExceptionHandler();
        app.UseHsSqlAgentMcp();
        app.UseHsSqlAgentAdminApi();
        app.MapControllers();

        if (state.ApprovalProvider == StandardDmlApprovalProvider.Webhook)
            app.MapHsSqlAgentWebhookApprovalCallback();

        app.UseHsSqlAgentAdminUi();
        return app;
    }

    /// <summary>
    /// Initializes and mounts the embedded surfaces. Call after host-owned
    /// PathBase restoration, routing, authentication and authorization.
    /// The host must explicitly call MapControllers().
    /// </summary>
    public static WebApplication UseHsSqlAgentEmbeddedHost(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        var state = app.Services.GetService<HsSqlAgentStandardHostState>();
        if (state is not { Embedded: true })
            throw new InvalidOperationException("Call AddHsSqlAgentEmbeddedHost() before builder.Build().");

        ValidateApprovalComposition(app.Services, state);
        app.UseHsSqlAgentAdminApi();
        app.UseHsSqlAgentMcp();

        // This machine endpoint is deliberately outside the browser Admin API.
        // The existing mount PathBase guard still applies, and the callback
        // handler independently authenticates HMAC, timestamp and exact body.
        var properties = ((IApplicationBuilder)app).Properties;
        if (state.EmbeddedWebhookCallbackPath is { } callbackPath &&
            !properties.ContainsKey(EmbeddedWebhookMappedKey))
        {
            app.MapHsSqlAgentWebhookApprovalCallback(callbackPath).AllowAnonymous();
            properties[EmbeddedWebhookMappedKey] = true;
        }

        app.UseHsSqlAgentAdminUi();
        return app;
    }

    private static void ConfigureRuntime(HsSqlAgentRuntimeOptions options, IConfiguration configuration)
    {
        options.RequireRedisTls = ReadSetting(configuration, "RequireRedisTls", false);
        BindSection(configuration, "SecretProtection", options.SecretProtection);
        BootstrapConfiguration.Bind(configuration, options.Bootstrap);
        BindSection(configuration, "Operability", options.Operability);
        NamedConnectionConfiguration.Bind(configuration, "CacheConfig", options.Cache);
        var namedRateLimiter = NamedConnectionConfiguration.Bind(configuration, "RateLimiter", options.RateLimiter);
        var namedPolicySync = NamedConnectionConfiguration.Bind(configuration, "SecurityPolicySync", options.SecurityPolicySync);
        var namedDeliverySync = NamedConnectionConfiguration.Bind(configuration, "OutboundDeliverySync", options.OutboundDeliverySync);
        var namedConcurrency = NamedConnectionConfiguration.Bind(configuration, "SqlConcurrency", options.SqlConcurrency);
        NamedConnectionConfiguration.Bind(configuration, "DmlApprovalStore", options.DmlApprovalStore);

        // Preserve existing aliases and connection fallback order. A canonical
        // RateLimiter value takes precedence over its historical RateLimiting key.
        if (configuration["RateLimiter:PermitLimit"] is null)
            options.RateLimiter.PermitLimit = ReadSetting(configuration,
                "RateLimiting:PermitLimit", options.RateLimiter.PermitLimit);
        if (configuration["RateLimiter:WindowSeconds"] is null)
            options.RateLimiter.WindowSeconds = ReadSetting(configuration,
                "RateLimiting:WindowSeconds", options.RateLimiter.WindowSeconds);

        // Legacy fallback only consumes legacy inline strings. A named
        // connection is deliberately not inherited by an unrelated consumer.
        var legacyCache = configuration["CacheConfig:ConnectionString"] ?? string.Empty;
        var legacyLimiter = configuration["RateLimiter:ConnectionString"] ?? legacyCache;
        if (!namedRateLimiter)
            options.RateLimiter.ConnectionString = legacyLimiter;
        if (!namedPolicySync)
            options.SecurityPolicySync.ConnectionString = configuration["SecurityPolicySync:ConnectionString"] ?? legacyLimiter;
        if (!namedDeliverySync)
            options.OutboundDeliverySync.ConnectionString = configuration["OutboundDeliverySync:ConnectionString"] ?? legacyLimiter;
        if (!namedConcurrency)
            options.SqlConcurrency.ConnectionString = configuration["SqlConcurrency:ConnectionString"] ?? legacyLimiter;
    }

    // Use the framework's typed binder for owned sections only. Do not scan
    // unrelated host configuration or forward conversion exceptions: their
    // inner exceptions can include credentials supplied as malformed values.
    internal static void BindSection(IConfiguration configuration, string path, object options)
    {
        try
        {
            configuration.GetSection(path).Bind(options, binder => binder.ErrorOnUnknownConfiguration = true);
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException($"Configuration section '{path}' contains an invalid value or unknown setting.");
        }
    }

    private static T ReadSetting<T>(IConfiguration configuration, string path, T defaultValue)
    {
        try
        {
            return configuration.GetValue(path, defaultValue)!;
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException($"Configuration setting '{path}' has an invalid {typeof(T).Name} value.");
        }
    }

    private static StandardDmlApprovalProvider ConfigureDmlApproval(
        IServiceCollection services,
        IConfiguration configuration,
        string? publicEmbeddedCallbackPath)
    {
        var configuredProvider = configuration[DmlApprovalProviderKey]?.Trim();
        if (string.IsNullOrEmpty(configuredProvider)
            || string.Equals(configuredProvider, McpElicitationProvider, StringComparison.OrdinalIgnoreCase))
        {
            return StandardDmlApprovalProvider.McpElicitation;
        }

        if (string.Equals(configuredProvider, WebhookProvider, StringComparison.OrdinalIgnoreCase))
        {
            if (publicEmbeddedCallbackPath is not null &&
                (!Uri.TryCreate(configuration["DmlApproval:Webhook:CallbackUrl"], UriKind.Absolute, out var callback) ||
                 !MatchesEmbeddedCallback(callback, publicEmbeddedCallbackPath)))
                throw new InvalidOperationException("DmlApproval:Webhook:CallbackUrl must match the embedded public callback path.");

            void ConfigureWebhook(WebhookApprovalOptions options)
            {
                BindSection(configuration, "DmlApproval:Webhook", options);
                if (publicEmbeddedCallbackPath is not null &&
                    !MatchesEmbeddedCallback(options.CallbackUrl, publicEmbeddedCallbackPath))
                    throw new InvalidOperationException("DmlApproval:Webhook:CallbackUrl must match the embedded public callback path.");
                WebhookApprovalServiceCollectionExtensions.ValidateOptions(options);
            }

            // Fail invalid standard-host configuration before any store migration,
            // and use the same check when the options are subsequently resolved.
            ConfigureWebhook(new WebhookApprovalOptions());
            services.AddHsSqlAgentWebhookApproval(ConfigureWebhook);
            return StandardDmlApprovalProvider.Webhook;
        }

        throw new InvalidOperationException(
            $"Unsupported {DmlApprovalProviderKey} '{configuredProvider}'. " +
            $"Supported values are {McpElicitationProvider} and {WebhookProvider}.");
    }

    private static bool MatchesEmbeddedCallback(Uri? callback, string expectedPath) =>
        callback is { IsAbsoluteUri: true } &&
        callback.Scheme is "http" or "https" &&
        callback.UserInfo.Length == 0 && callback.Query.Length == 0 && callback.Fragment.Length == 0 &&
        string.Equals(callback.AbsolutePath, expectedPath, StringComparison.Ordinal);

    private static void ValidateApprovalComposition(
        IServiceProvider services,
        HsSqlAgentStandardHostState state)
    {
        var provider = services.GetService<IDmlApprovalProvider>();

        if (state.ApprovalProvider == StandardDmlApprovalProvider.McpElicitation)
        {
            if (provider is not null)
            {
                throw new InvalidOperationException(
                    "HsSqlAgent standard hosting is configured for MCP Elicitation, " +
                    "but a custom IDmlApprovalProvider was registered. " +
                    "Use HsSqlAgent.Server modular registration for custom provider composition.");
            }

            return;
        }

        if (provider is not WebhookDmlApprovalProvider)
        {
            throw new InvalidOperationException(
                "HsSqlAgent standard hosting is configured for Webhook approval, " +
                "but the expected WebhookDmlApprovalProvider is not registered.");
        }
    }

    private sealed record HsSqlAgentStandardHostState(StandardDmlApprovalProvider ApprovalProvider, bool Embedded,
        string? EmbeddedWebhookCallbackPath);

    private enum StandardDmlApprovalProvider
    {
        McpElicitation,
        Webhook
    }
}
