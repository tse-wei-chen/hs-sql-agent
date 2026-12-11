using Admin.Service.Data;
using HsSqlAgent.Approvals;
using HsSqlAgent.Server.Models;
using HsSqlAgent.Approvals.Webhook;
using HsSqlAgent.Hosting;
using HsSqlAgent.Server.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace HsSqlAgent.Server.Test.Hosting;

public sealed class HsSqlAgentStandardHostTests
{
    private const string Secret = "standard-host-secret-that-is-at-least-32-bytes";

    [Fact]
    public void StandardHost_DefaultsToMcpElicitationWithoutRegisteringProvider()
    {
        var builder = CreateBuilder();

        builder.AddHsSqlAgentStandardHost();

        Assert.DoesNotContain(
            builder.Services,
            descriptor => descriptor.ServiceType == typeof(IDmlApprovalProvider));
    }

    [Fact]
    public void StandardHost_WebhookSelectorRegistersAndBindsWebhookProvider()
    {
        var builder = CreateBuilder();
        builder.Configuration["DmlApproval:Provider"] = "Webhook";
        builder.Configuration["DmlApproval:Webhook:Endpoint"] =
            "https://approval.example.test/hssqlagent/requests";
        builder.Configuration["DmlApproval:Webhook:CallbackUrl"] =
            "https://sql-agent.example.test/api/hs-sql-agent/approvals/webhook";
        builder.Configuration["DmlApproval:Webhook:SigningSecret"] = Secret;

        builder.AddHsSqlAgentStandardHost();

        using var services = builder.Services.BuildServiceProvider();
        Assert.IsType<WebhookDmlApprovalProvider>(services.GetRequiredService<IDmlApprovalProvider>());

        var options = services.GetRequiredService<IOptions<WebhookApprovalOptions>>().Value;
        Assert.Equal(
            "https://approval.example.test/hssqlagent/requests",
            options.Endpoint?.AbsoluteUri);
        Assert.Equal(
            "https://sql-agent.example.test/api/hs-sql-agent/approvals/webhook",
            options.CallbackUrl?.AbsoluteUri);
        Assert.Equal(Secret, options.SigningSecret);
    }

    [Fact]
    public void StandardHost_RejectsUnsupportedApprovalProvider()
    {
        var builder = CreateBuilder();
        builder.Configuration["DmlApproval:Provider"] = "AnythingElse";

        var exception = Assert.Throws<InvalidOperationException>(
            () => builder.AddHsSqlAgentStandardHost());

        Assert.Contains("McpElicitation", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Webhook", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StandardHost_RejectsPreRegisteredCustomApprovalProvider()
    {
        var builder = CreateBuilder();
        builder.Services.AddSingleton<IDmlApprovalProvider, ExistingProvider>();

        Assert.Throws<InvalidOperationException>(
            () => builder.AddHsSqlAgentStandardHost());
    }

    [Fact]
    public void PackageBoundary_ServerDoesNotReferenceHostingOrWebhook()
    {
        var references = typeof(HsSqlAgentRegistrationBuilder)
            .Assembly
            .GetReferencedAssemblies()
            .Select(name => name.Name)
            .ToArray();

        Assert.DoesNotContain("HsSqlAgent.Hosting", references);
        Assert.DoesNotContain("HsSqlAgent.Approvals.Webhook", references);
    }

    [Fact]
    public void PackageBoundary_HostingReferencesServerAndWebhook()
    {
        var references = typeof(HsSqlAgentStandardHostExtensions)
            .Assembly
            .GetReferencedAssemblies()
            .Select(name => name.Name)
            .ToArray();

        Assert.Contains("HsSqlAgent.Server", references);
        Assert.Contains("HsSqlAgent.Approvals.Webhook", references);
    }

    [Fact]
    public void EmbeddedHost_RegistersBuiltInIdentityAndRejectsRootPresetMapping()
    {
        var builder = CreateBuilder();
        builder.Configuration["Mcp:PublicEndpoint"] = "https://example.test/gateway/sql-agent/mcp";
        builder.AddHsSqlAgentEmbeddedHost("/sql-agent", externalPathBase: "/gateway");
        using var app = builder.Build();
        Assert.NotNull(app.Services.GetRequiredService<IOptions<Auth.Service.Models.EnterpriseIdentitySettings>>());
        Assert.Throws<InvalidOperationException>(() => app.UseHsSqlAgentStandardHost());
    }

    [Fact]
    public void EmbeddedHost_RejectsMismatchedPublicEndpoint()
    {
        var builder = CreateBuilder();
        Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentEmbeddedHost("/sql-agent"));
    }

    [Fact]
    public void EmbeddedHost_WebhookUsesExplicitPublicMachineCallback()
    {
        var builder = CreateBuilder();
        builder.Configuration["Mcp:PublicEndpoint"] = "https://example.test/gateway/sql-agent/mcp";
        ConfigureWebhook(builder, "https://example.test/gateway/sql-agent/webhooks/approvals");

        builder.AddHsSqlAgentEmbeddedHost("/sql-agent", externalPathBase: "/gateway");

        using var services = builder.Services.BuildServiceProvider();
        Assert.IsType<WebhookDmlApprovalProvider>(services.GetRequiredService<IDmlApprovalProvider>());
        Assert.Equal("https://example.test/gateway/sql-agent/webhooks/approvals",
            services.GetRequiredService<IOptions<WebhookApprovalOptions>>().Value.CallbackUrl?.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://example.test/api/hs-sql-agent/approvals/webhook")]
    [InlineData("https://example.test/sql-agent/webhooks/approvals")]
    [InlineData("https://example.test/gateway/sql-agent/webhooks/approvals?alias=1")]
    public void EmbeddedHost_RejectsWebhookCallbackOutsideExactPublicMount(string callbackUrl)
    {
        var builder = CreateBuilder();
        builder.Configuration["Mcp:PublicEndpoint"] = "https://example.test/gateway/sql-agent/mcp";
        ConfigureWebhook(builder, callbackUrl);
        Assert.Throws<InvalidOperationException>(() =>
            builder.AddHsSqlAgentEmbeddedHost("/sql-agent", externalPathBase: "/gateway"));
    }

    private static void ConfigureWebhook(WebApplicationBuilder builder, string callbackUrl)
    {
        builder.Configuration["DmlApproval:Provider"] = "Webhook";
        builder.Configuration["DmlApproval:Webhook:Endpoint"] = "https://approval.example.test/requests";
        builder.Configuration["DmlApproval:Webhook:CallbackUrl"] = callbackUrl;
        builder.Configuration["DmlApproval:Webhook:SigningSecret"] = Secret;
    }

    [Fact]
    public void EmbeddedHost_HostPolicyDoesNotRequireBuiltInJwtSecret()
    {
        var builder = CreateBuilder();
        builder.Configuration["Mcp:PublicEndpoint"] = "https://example.test/sql-agent/mcp";
        builder.Configuration["JwtSettings:SecretKey"] = null;
        builder.Services.AddAuthorization(options => options.AddPolicy("Host.SqlAgent", policy => policy.RequireAuthenticatedUser()));
        builder.AddHsSqlAgentEmbeddedHost("/sql-agent", hostAuthorizationPolicy: "Host.SqlAgent");
        using var app = builder.Build();
        Assert.Null(app.Services.GetService<Auth.Service.Interfaces.IAuthService>());
    }

    [Fact]
    public void StandardHost_BindsCanonicalConfigurationWithLegacyFallback()
    {
        var builder = CreateBuilder();
        builder.Configuration["RateLimiting:PermitLimit"] = "11";
        builder.Configuration["RateLimiting:WindowSeconds"] = "60";
        builder.Configuration["RateLimiter:PermitLimit"] = "25";
        builder.Configuration["JwtSettings:AccessTokenExpirationMinutes"] = "15";
        builder.Configuration["Authentication:LockoutMinutes"] = "20";
        builder.Configuration["PasswordReset:SmtpEnableSsl"] = "false";
        builder.Configuration["SqlConcurrency:LeaseSeconds"] = "45";
        builder.Configuration["DmlApprovalStore:Provider"] = "Redis";
        builder.Configuration["DmlApprovalStore:ConnectionString"] = "redis.example.test:6379";
        builder.Configuration["DmlApprovalStore:KeyPrefix"] = "test:approval:";

        builder.AddHsSqlAgentStandardHost();

        using var services = builder.Services.BuildServiceProvider();
        var runtime = services.GetRequiredService<HsSqlAgent.Server.Models.HsSqlAgentRuntimeOptions>();
        var auth = services.GetRequiredService<HsSqlAgent.Server.Models.HsSqlAgentBuiltInAuthOptions>();
        Assert.Equal(25, runtime.RateLimiter.PermitLimit);
        Assert.Equal(60, runtime.RateLimiter.WindowSeconds);
        Assert.Equal(45, runtime.SqlConcurrency.LeaseSeconds);
        Assert.Equal("Redis", runtime.DmlApprovalStore.Provider);
        Assert.Equal("redis.example.test:6379", runtime.DmlApprovalStore.ConnectionString);
        Assert.Equal("test:approval:", runtime.DmlApprovalStore.KeyPrefix);
        Assert.Equal(15, auth.Jwt.AccessTokenExpirationMinutes);
        Assert.Equal(20, auth.Jwt.SignInLockoutMinutes);
        Assert.False(auth.PasswordReset.SmtpEnableSsl);
        Assert.Equal("Memory", runtime.Cache.Provider);
    }

    [Theory]
    [InlineData("RateLimiting:PermitLimit", "RateLimiting:PermitLimit")]
    [InlineData("SqlConcurrency:LeaseSeconds", "SqlConcurrency")]
    [InlineData("JwtSettings:AccessTokenExpirationMinutes", "JwtSettings")]
    [InlineData("PasswordReset:SmtpEnableSsl", "PasswordReset")]
    [InlineData("Authentication:LockoutMinutes", "Authentication:LockoutMinutes")]
    public void StandardHost_RejectsMalformedSettingWithoutEchoingItsValue(string key, string path)
    {
        var builder = CreateBuilder();
        const string invalid = "invalid-sensitive-test-value";
        builder.Configuration[key] = invalid;

        var exception = Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentStandardHost());

        Assert.Contains(path, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(invalid, exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void StandardHost_RejectsUnknownOwnedOption()
    {
        var builder = CreateBuilder();
        builder.Configuration["SqlConcurrency:LeaseSecnds"] = "45";

        var exception = Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentStandardHost());

        Assert.Contains("SqlConcurrency", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedHost_DoesNotBindDisabledIdentityOrHostTelemetry()
    {
        var builder = CreateBuilder();
        builder.Configuration["Mcp:PublicEndpoint"] = "https://example.test/sql-agent/mcp";
        builder.Configuration["JwtSettings:SecretKey"] = null;
        builder.Configuration["JwtSettings:AccessTokenExpirationMinutes"] = "invalid";
        builder.Configuration["Telemetry:PrometheusPort"] = "invalid";
        builder.Services.AddAuthorization(options => options.AddPolicy("Host.SqlAgent", policy => policy.RequireAuthenticatedUser()));

        builder.AddHsSqlAgentEmbeddedHost("/sql-agent", hostAuthorizationPolicy: "Host.SqlAgent");

        using var app = builder.Build();
        Assert.Null(app.Services.GetService<HsSqlAgent.Server.Models.HsSqlAgentBuiltInAuthOptions>());
        Assert.Null(app.Services.GetService<HsSqlAgent.Server.Models.TelemetryOptions>());
    }

    [Fact]
    public void StandardHost_UsesEffectiveConfigurationAndReplacesExplicitOidcScopes()
    {
        var builder = CreateBuilder();
        using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            """{"JwtSettings":{"AccessTokenExpirationMinutes":12},"EnterpriseIdentity":{"Scopes":["openid","custom-profile"]}}"""));
        builder.Configuration.AddJsonStream(json);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["JwtSettings:AccessTokenExpirationMinutes"] = "27"
        });

        builder.AddHsSqlAgentStandardHost();

        using var services = builder.Services.BuildServiceProvider();
        var auth = services.GetRequiredService<HsSqlAgent.Server.Models.HsSqlAgentBuiltInAuthOptions>();
        Assert.Equal(27, auth.Jwt.AccessTokenExpirationMinutes);
        Assert.Equal(new[] { "openid", "custom-profile" }, auth.EnterpriseIdentity.Scopes);
    }

    [Fact]
    public void NamedBootstrap_BindsSecretsByResourceNameAndDefaults()
    {
        var builder = CreateBuilder();
        using var json = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            """
            {"Bootstrap":{"Enabled":true,"Databases":{
              "sales":{"Provider":"Postgres","McpKeys":{"sales-reader":{"AllowedTools":["get_tables","execute_query_sql"]}}},
              "inventory":{"Provider":"Sqlite","McpKeys":{"inventory-reader":{}}}
            }}}
            """));
        builder.Configuration.AddJsonStream(json);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bootstrap:Databases:sales:Password"] = "fixture-db-password",
            ["Bootstrap:Databases:sales:McpKeys:sales-reader:Key"] = "fixture-sales-key",
            ["Bootstrap:Databases:inventory:McpKeys:inventory-reader:Key"] = "fixture-inventory-key"
        });

        builder.AddHsSqlAgentStandardHost();

        using var services = builder.Services.BuildServiceProvider();
        var resources = services.GetRequiredService<IOptions<BootstrapOptions>>().Value.Databases;
        var sales = Assert.Single(resources, database => database.BootstrapId == "sales");
        var inventory = Assert.Single(resources, database => database.BootstrapId == "inventory");
        Assert.Equal("fixture-db-password", sales.Password);
        Assert.Equal("sales-reader", Assert.Single(sales.McpKeys).BootstrapId);
        Assert.Equal("fixture-sales-key", Assert.Single(sales.McpKeys).Key);
        Assert.Equal("get_tables,execute_query_sql", Assert.Single(sales.McpKeys).AllowedTools);
        Assert.Equal("fixture-inventory-key", Assert.Single(inventory.McpKeys).Key);
        Assert.Null(Assert.Single(inventory.McpKeys).AllowedTools);
    }

    [Theory]
    [InlineData("Bootstrap:Databases:0:Password", "Databases")]
    [InlineData("Bootstrap:Databases:sales:McpKeys:0:Key", "McpKeys")]
    [InlineData("Bootstrap:Databases:sales:BootstrapId", "BootstrapId")]
    [InlineData("Bootstrap:Databases:sales:McpKeys:sales-reader:AllowedTools:bad", "AllowedTools")]
    [InlineData("Bootstrap:Databases:sales:Typo", "Bootstrap")]
    public void NamedBootstrap_RejectsAmbiguousOrInvalidConfiguration(string path, string expected)
    {
        var builder = CreateBuilder();
        builder.Configuration["Bootstrap:Databases:sales:Provider"] = "Postgres";
        builder.Configuration["Bootstrap:Databases:sales:McpKeys:sales-reader:Key"] = "fixture-key";
        builder.Configuration[path] = "invalid-sensitive-test-value";

        var error = Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentStandardHost());
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("invalid-sensitive-test-value", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void NamedBootstrap_RejectsDuplicateGlobalMcpKeyId()
    {
        var builder = CreateBuilder();
        builder.Configuration["Bootstrap:Databases:sales:Provider"] = "Postgres";
        builder.Configuration["Bootstrap:Databases:inventory:Provider"] = "Sqlite";
        builder.Configuration["Bootstrap:Databases:sales:McpKeys:reader:Key"] = "first-fixture-key";
        builder.Configuration["Bootstrap:Databases:inventory:McpKeys:reader:Key"] = "second-fixture-key";

        var error = Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentStandardHost());
        Assert.Contains("duplicate global MCP key identifier", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LegacyBootstrap_RejectsNamedKeysInIndexedDatabase()
    {
        var builder = CreateBuilder();
        builder.Configuration["Bootstrap:Databases:0:BootstrapId"] = "sales";
        builder.Configuration["Bootstrap:Databases:0:Provider"] = "Postgres";
        builder.Configuration["Bootstrap:Databases:0:McpKeys:sales-reader:Key"] = "fixture-key";

        var error = Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentStandardHost());
        Assert.Contains("McpKeys", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NamedBootstrap_UpgradeFromIndexedPreservesPersistedIdentityAndAuthorization()
    {
        var directory = Directory.CreateTempSubdirectory("hsa-bootstrap-");
        try
        {
            var legacy = CreateBuilder();
            var connection = "Data Source=" + Path.Combine(directory.FullName, "admin.db");
            legacy.Configuration["AdminDatabase:ConnectionString"] = connection;
            legacy.Configuration["Bootstrap:Enabled"] = "true";
            legacy.Configuration["Bootstrap:Databases:0:BootstrapId"] = "sales";
            legacy.Configuration["Bootstrap:Databases:0:Provider"] = "Sqlite";
            legacy.Configuration["Bootstrap:Databases:0:Database"] = "sales.db";
            legacy.Configuration["Bootstrap:Databases:0:McpKeys:0:BootstrapId"] = "sales-reader";
            legacy.Configuration["Bootstrap:Databases:0:McpKeys:0:Key"] = "fixture-sales-key";
            legacy.AddHsSqlAgentStandardHost();

            int databaseId, keyId;
            string keyHash;
            using (var app = legacy.Build())
            {
                app.InitializeHsSqlAgent();
                using var scope = app.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AdminContext>();
                databaseId = db.DbManagement.Single().Id;
                var key = db.McpAccessKeys.Single();
                keyId = key.Id;
                keyHash = key.KeyHash!;
                Assert.Equal("get_schemas,get_tables,get_columns,execute_query_sql", key.AllowedTools);
            }

            var named = CreateBuilder();
            named.Configuration["AdminDatabase:ConnectionString"] = connection;
            named.Configuration["Bootstrap:Enabled"] = "true";
            named.Configuration["Bootstrap:Databases:inventory:Provider"] = "Sqlite";
            named.Configuration["Bootstrap:Databases:inventory:Database"] = "inventory.db";
            named.Configuration["Bootstrap:Databases:sales:Provider"] = "Sqlite";
            named.Configuration["Bootstrap:Databases:sales:Database"] = "sales.db";
            named.Configuration["Bootstrap:Databases:sales:Name"] = "Renamed Sales";
            // No raw key: the existing persisted hash and grant must survive.
            named.Configuration["Bootstrap:Databases:sales:McpKeys:sales-reader:Name"] = "Renamed Reader";
            named.AddHsSqlAgentStandardHost();
            using (var app = named.Build())
            {
                app.InitializeHsSqlAgent();
                app.InitializeHsSqlAgent();
                using var scope = app.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AdminContext>();
                Assert.Equal(2, db.DbManagement.Count());
                var sales = db.DbManagement.Single(item => item.BootstrapId == "sales");
                Assert.Equal(databaseId, sales.Id);
                Assert.Equal("Renamed Sales", sales.Name);
                var key = db.McpAccessKeys.Single();
                Assert.Equal(keyId, key.Id);
                Assert.Equal(databaseId, key.DbManagementId);
                Assert.Equal(keyHash, key.KeyHash);
                Assert.Equal("get_schemas,get_tables,get_columns,execute_query_sql", key.AllowedTools);
                Assert.Equal("Renamed Reader", key.Name);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void NamedConnections_ShareRedisConfigurationWithoutChangingConsumerPolicies()
    {
        var builder = CreateBuilder();
        builder.Configuration["Connections:redis-main:Provider"] = "Redis";
        builder.Configuration["Connections:redis-main:ConnectionString"] = "redis.example.test:6379";
        builder.Configuration["Connections:redis-main:Password"] = "fixture-redis-password";
        foreach (var section in new[] { "CacheConfig", "RateLimiter", "SecurityPolicySync", "OutboundDeliverySync", "SqlConcurrency", "DmlApprovalStore" })
            builder.Configuration[section + ":Connection"] = "redis-main";
        builder.Configuration["RateLimiter:KeyPrefix"] = "test:limits:";
        builder.Configuration["SqlConcurrency:LeaseSeconds"] = "45";

        builder.AddHsSqlAgentStandardHost();

        using var services = builder.Services.BuildServiceProvider();
        var runtime = services.GetRequiredService<HsSqlAgentRuntimeOptions>();
        Assert.Equal("Redis", runtime.Cache.Provider);
        Assert.Equal("Redis", runtime.RateLimiter.Provider);
        Assert.Equal("Redis", runtime.SecurityPolicySync.Provider);
        Assert.Equal("Redis", runtime.OutboundDeliverySync.Provider);
        Assert.Equal("Redis", runtime.SqlConcurrency.Provider);
        Assert.Equal("Redis", runtime.DmlApprovalStore.Provider);
        var resolved = runtime.Cache.ConnectionString;
        Assert.Equal("fixture-redis-password", StackExchange.Redis.ConfigurationOptions.Parse(resolved).Password);
        Assert.All(new[] { runtime.RateLimiter.ConnectionString, runtime.SecurityPolicySync.ConnectionString,
            runtime.OutboundDeliverySync.ConnectionString, runtime.SqlConcurrency.ConnectionString,
            runtime.DmlApprovalStore.ConnectionString }, value => Assert.Equal(resolved, value));
        Assert.Equal("test:limits:", runtime.RateLimiter.KeyPrefix);
        Assert.Equal("FailClosed", runtime.SqlConcurrency.FailureMode);
        Assert.Equal(45, runtime.SqlConcurrency.LeaseSeconds);
    }

    [Fact]
    public void NamedConnections_AdminPostgresSeparatesPasswordAndPreservesDriverOptions()
    {
        var builder = CreateBuilder();
        builder.Configuration["AdminDatabase:Provider"] = null;
        builder.Configuration["AdminDatabase:ConnectionString"] = null;
        builder.Configuration["AdminDatabase:Connection"] = "admin";
        builder.Configuration["Connections:admin:Provider"] = "Postgres";
        builder.Configuration["Connections:admin:ConnectionString"] =
            "Host=postgres;Database=agent;Username=agent;SSL Mode=Require";
        builder.Configuration["Connections:admin:Password"] = "fixture;password=with-delimiters";

        builder.AddHsSqlAgentStandardHost();

        using var services = builder.Services.BuildServiceProvider();
        var admin = services.GetRequiredService<HsSqlAgentAdminStoreOptions>();
        var connection = new Npgsql.NpgsqlConnectionStringBuilder(admin.ConnectionString);
        Assert.Equal("Postgres", admin.Provider);
        Assert.Equal("postgres", connection.Host);
        Assert.Equal("fixture;password=with-delimiters", connection.Password);
        Assert.Equal(Npgsql.SslMode.Require, connection.SslMode);
    }

    [Theory]
    [InlineData("CacheConfig:Connection", "missing", "missing named connection")]
    [InlineData("CacheConfig:Provider", "Memory", "cannot combine")]
    [InlineData("Connections:redis-main:Provider", "Sqlite", "compatible Provider")]
    [InlineData("Connections:redis-main:ConnectionString", "redis:6379,password=embedded", "invalid ConnectionString")]
    [InlineData("Connections:redis-main:Password", "sensitive,abortConnect=false", "invalid ConnectionString")]
    public void NamedConnections_RejectInvalidOrAmbiguousReferencesWithoutExposingCredentials(
        string key, string value, string expected)
    {
        var builder = CreateBuilder();
        builder.Configuration["CacheConfig:Connection"] = "redis-main";
        builder.Configuration["Connections:redis-main:Provider"] = "Redis";
        builder.Configuration["Connections:redis-main:ConnectionString"] = "redis:6379";
        builder.Configuration["Connections:redis-main:Password"] = "fixture-password";
        builder.Configuration[key] = value;

        var error = Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentStandardHost());
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-password", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("password=embedded", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive,abortConnect", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("redis:6379,ssl=false", false)]
    [InlineData("redis:6380,ssl=true", true)]
    public void NamedConnections_StrictRedisPolicyChecksResolvedConfiguration(string connection, bool valid)
    {
        var builder = CreateBuilder();
        builder.Configuration["RequireRedisTls"] = "true";
        builder.Configuration["CacheConfig:Connection"] = "redis-main";
        builder.Configuration["Connections:redis-main:Provider"] = "Redis";
        builder.Configuration["Connections:redis-main:ConnectionString"] = connection;
        if (valid) builder.AddHsSqlAgentStandardHost();
        else Assert.Contains("Cache requires", Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentStandardHost()).Message);
    }

    [Fact]
    public void StandardHost_StrictAdminStoreRejectsUnverifiedPostgres()
    {
        var builder = CreateBuilder();
        builder.Configuration["AdminDatabase:Provider"] = "Postgres";
        builder.Configuration["AdminDatabase:ConnectionString"] = "Host=db.example.test;SSL Mode=Require";
        builder.Configuration["AdminDatabase:RequireTls"] = "true";
        Assert.Contains("AdminStore requires", Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentStandardHost()).Message);
    }

    [Fact]
    public void NamedConnections_DoNotImplicitlyEnableOrSupplyOtherCapabilities()
    {
        var builder = CreateBuilder();
        builder.Configuration["CacheConfig:Connection"] = "redis-main";
        builder.Configuration["Connections:redis-main:Provider"] = "Redis";
        builder.Configuration["Connections:redis-main:ConnectionString"] = "redis:6379";
        // Unreferenced definitions are inert; only selected connections bind.
        builder.Configuration["Connections:unused:Provider"] = "invalid";

        builder.AddHsSqlAgentStandardHost();

        using var services = builder.Services.BuildServiceProvider();
        var runtime = services.GetRequiredService<HsSqlAgentRuntimeOptions>();
        Assert.Equal("Memory", runtime.RateLimiter.Provider);
        Assert.Equal(string.Empty, runtime.RateLimiter.ConnectionString);
        Assert.Equal("Memory", runtime.DmlApprovalStore.Provider);
        Assert.Equal("Memory", runtime.SqlConcurrency.Provider);
    }

    [Fact]
    public void NamedConnections_DoNotBypassSqlConcurrencyFailClosedContract()
    {
        var builder = CreateBuilder();
        builder.Configuration["Connections:redis-main:Provider"] = "Redis";
        builder.Configuration["Connections:redis-main:ConnectionString"] = "redis:6379";
        builder.Configuration["SqlConcurrency:Connection"] = "redis-main";
        builder.Configuration["SqlConcurrency:FailureMode"] = "FailOpen";

        var error = Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentStandardHost());
        Assert.Contains("requires FailClosed", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void StandardHost_RejectsIncompleteWebhookDuringRegistration()
    {
        var builder = CreateBuilder();
        builder.Configuration["DmlApproval:Provider"] = "Webhook";

        var error = Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentStandardHost());

        Assert.Contains("Webhook approval Endpoint", error.Message, StringComparison.Ordinal);
    }

    private static WebApplicationBuilder CreateBuilder()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });

        builder.Configuration["AdminDatabase:Provider"] = "Sqlite";
        builder.Configuration["AdminDatabase:ConnectionString"] = "Data Source=standard-host-test.db";
        builder.Configuration["JwtSettings:SecretKey"] = new string('J', 64);
        builder.Configuration["McpKeySettings:HmacSecretKey"] = new string('H', 64);
        var secrets = Common.Services.TestSecrets.Create();
        builder.Configuration["SecretProtection:DatabasePasswords:ActiveKeyId"] = "db-1";
        builder.Configuration["SecretProtection:DatabasePasswords:Keys:db-1"] = secrets.DatabasePasswords.Keys["db-1"];
        builder.Configuration["SecretProtection:DmlPayloads:ActiveKeyId"] = "dml-1";
        builder.Configuration["SecretProtection:DmlPayloads:Keys:dml-1"] = secrets.DmlPayloads.Keys["dml-1"];
        builder.Configuration["SecretProtection:DmlFingerprintKey"] = secrets.DmlFingerprintKey;
        builder.Configuration["Mcp:PublicEndpoint"] = "http://localhost:8080/mcp";
        return builder;
    }

    private sealed class ExistingProvider : IDmlApprovalProvider
    {
        public ValueTask<DmlApprovalResult> RequestApprovalAsync(
            DmlApprovalRequest request,
            CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(DmlApprovalResult.Reject(request));
    }
}
