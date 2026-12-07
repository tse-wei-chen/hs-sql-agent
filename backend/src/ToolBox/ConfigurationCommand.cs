using HsSqlAgent.Hosting;
using HsSqlAgent.Server.Models;
using StackExchange.Redis;

internal static class ConfigurationCommand
{
    internal static async Task<int> RunAsync(WebApplicationBuilder builder, bool doctor)
    {
        HsSqlAgentAdminStoreOptions admin;
        HsSqlAgentRuntimeOptions runtime;
        try
        {
            builder.AddHsSqlAgentStandardHost();
            // The preset registers its bound options as instances. Do not
            // construct a second service provider or resolve runtime services.
            admin = Options<HsSqlAgentAdminStoreOptions>(builder.Services);
            runtime = Options<HsSqlAgentRuntimeOptions>(builder.Services);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FAIL {SafeArea(error)}: invalid or missing configuration. Check the setting type, required values and selected provider.");
            return 1;
        }

        try
        {
            using var connection = DeploymentDependencyProbes.CreateAdminProbe(admin);
        }
        catch (Exception)
        {
            Console.Error.WriteLine("FAIL AdminDatabase: invalid connection string.");
            return 1;
        }

        var redis = DeploymentDependencyProbes.RedisTargets(runtime);

        foreach (var target in redis)
        {
            try { _ = ConfigurationOptions.Parse(target.ConnectionString); }
            catch (Exception)
            {
                Console.Error.WriteLine($"FAIL {target.Area}: invalid Redis connection configuration.");
                return 1;
            }
        }

        Console.WriteLine("PASS Configuration: standard Hosting registration and connection syntax.");
        if (!doctor)
        {
            Console.WriteLine("Offline validation only; dependency access, persisted state and HTTP readiness are not checked.");
            return 0;
        }

        var success = true;
        try
        {
            await DeploymentDependencyProbes.ProbeAdminAsync(admin, requireInitialized: false, CancellationToken.None);
            Console.WriteLine("PASS AdminDatabase: connection and read-only probe.");
        }
        catch (Exception)
        {
            Console.Error.WriteLine("FAIL AdminDatabase: unavailable, uninitialized SQLite store, or authentication failed.");
            success = false;
        }

        foreach (var target in redis)
        {
            try
            {
                await DeploymentDependencyProbes.ProbeRedisAsync(target.ConnectionString, CancellationToken.None);
                Console.WriteLine($"PASS Redis ({target.Area}): connection and PING.");
            }
            catch (Exception)
            {
                Console.Error.WriteLine($"FAIL Redis ({target.Area}): connection or authentication failed.");
                success = false;
            }
        }

        Console.WriteLine("Doctor does not run migrations, bootstrap, target SQL, OIDC discovery, webhook requests or public HTTP probes.");
        return success ? 0 : 1;
    }

    private static T Options<T>(IServiceCollection services) where T : class =>
        (T)services.Single(descriptor => descriptor.ServiceType == typeof(T)).ImplementationInstance!;

    // Return only code-owned names. Existing lower-level messages can contain
    // caller input (including a malformed secret placed in a provider field).
    private static string SafeArea(Exception error)
    {
        var message = error.Message;
        foreach (var (prefix, area) in new (string, string)[]
        {
            ("Configuration section 'Bootstrap", "Bootstrap"),
            ("Configuration setting 'Bootstrap", "Bootstrap"),
            ("Each named Bootstrap", "Bootstrap"),
            ("Configuration section 'Connections", "Connections"),
            ("Configuration section 'SecretProtection", "SecretProtection"),
            ("SecretProtection:", "SecretProtection"),
            ("Secret key", "SecretProtection"),
            ("Secret protection", "SecretProtection"),
            ("DML fingerprint key", "SecretProtection"),
            ("BuiltInAuth Jwt SecretKey", "JwtSettings:SecretKey"),
            ("Mcp HmacSecretKey", "McpKeySettings:HmacSecretKey"),
            ("Mcp:PublicEndpoint", "Mcp:PublicEndpoint"),
            ("Missing AdminDatabase", "AdminDatabase:ConnectionString"),
            ("Admin database", "AdminDatabase"),
            ("AdminStore", "AdminDatabase"),
            ("Unsupported admin database", "AdminDatabase:Provider"),
            ("OIDC Authority", "EnterpriseIdentity"),
            ("Webhook approval", "DmlApproval:Webhook"),
            ("Webhook callback", "DmlApproval:Webhook"),
            ("Unsupported DmlApproval:Provider", "DmlApproval:Provider"),
            ("SqlConcurrency", "SqlConcurrency"),
            ("Redis SQL concurrency", "SqlConcurrency"),
            ("Redis Sentinel", "SqlConcurrency"),
            ("Unsupported SQL concurrency", "SqlConcurrency"),
            ("Unsupported cache provider", "CacheConfig"),
            ("CacheConnectionString", "CacheConfig"),
            ("CacheKeyPrefix", "CacheConfig"),
            ("Unsupported rate limiter", "RateLimiter"),
            ("RateLimiter", "RateLimiter"),
            ("Unsupported security policy", "SecurityPolicySync"),
            ("SecurityPolicySync", "SecurityPolicySync"),
            ("Unsupported outbound delivery", "OutboundDeliverySync"),
            ("OutboundDeliverySync", "OutboundDeliverySync"),
            ("Unsupported DML approval store", "DmlApprovalStore"),
            ("DML approval store", "DmlApprovalStore"),
            ("Telemetry", "Telemetry"),
            ("Operability", "Operability")
        })
            if (message.StartsWith(prefix, StringComparison.Ordinal)) return area;

        foreach (var area in new[] { "AdminDatabase", "Mcp", "JwtSettings", "Authentication",
            "PasswordReset", "EnterpriseIdentity", "Operability", "Telemetry", "CacheConfig", "RateLimiter",
            "RateLimiting", "SecurityPolicySync", "OutboundDeliverySync", "SqlConcurrency", "DmlApprovalStore",
            "DmlApproval:Webhook" })
        {
            if (message.StartsWith($"Configuration section '{area}'", StringComparison.Ordinal) ||
                message.StartsWith($"Configuration setting '{area}:", StringComparison.Ordinal))
                return area;
        }

        return "Configuration";
    }
}
