using HsSqlAgent.Approvals;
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
