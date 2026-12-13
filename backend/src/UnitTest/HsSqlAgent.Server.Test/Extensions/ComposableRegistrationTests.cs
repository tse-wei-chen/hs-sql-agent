using Auth.Service.Data;
using Auth.Service.Interfaces;
using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HsSqlAgent.Server.Test.Extensions;

public class ComposableRegistrationTests
{
    [Fact]
    public void SeparateCoreBuilders_ReuseOneRuntimeRegistration()
    {
        var services = new ServiceCollection();
        var first = services.AddHsSqlAgentCore();
        first.AddHsSqlAgentRuntime(options => options.SecretProtection = Common.Services.TestSecrets.Create());
        var descriptorsAfterFirst = services.Count;

        // A second package can call AddHsSqlAgentCore independently without
        // installing duplicate runtimes, options, policies or hosted services.
        var second = services.AddHsSqlAgentCore();
        second.AddHsSqlAgentRuntime();
        Assert.Equal(descriptorsAfterFirst, services.Count);
        Assert.Single(services, d => d.ServiceType == typeof(HsSqlAgentRuntimeOptions));
    }

    [Fact]
    public void SeparateCoreBuilders_CannotOverrideAlreadyConfiguredRuntime()
    {
        var services = new ServiceCollection();
        services.AddHsSqlAgentCore()
            .AddHsSqlAgentRuntime(o => { o.SecretProtection = Common.Services.TestSecrets.Create(); o.DmlApprovalStore.Provider = "Memory"; });

        var second = services.AddHsSqlAgentCore();
        var error = Assert.Throws<InvalidOperationException>(() =>
            second.AddHsSqlAgentRuntime(o => o.DmlApprovalStore.Provider = "Redis"));
        Assert.Contains("already registered", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SeparateCoreBuilders_CannotMixBuiltInAndHostAuthorization()
    {
        var services = new ServiceCollection();
        services.AddHsSqlAgentCore()
            .AddHsSqlAgentHostAuthorization("Host.Agent");

        var anotherModule = services.AddHsSqlAgentCore();
        var error = Assert.Throws<InvalidOperationException>(() =>
            anotherModule.AddHsSqlAgentBuiltInAuth());
        Assert.Contains("mutually exclusive", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AddHsSqlAgentCore_RejectsConflictingLegacyOptionsFromIndependentModule()
    {
        var services = new ServiceCollection();
        services.AddHsSqlAgentCore(CreateOptions()).AddHsSqlAgentRuntime(options => options.SecretProtection = Common.Services.TestSecrets.Create());

        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddHsSqlAgentCore(CreateOptions()));
        Assert.Contains("already configured", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AddHsSqlAgentCore_DoesNotInstallOptionalModules()
    {
        var services = new ServiceCollection();

        services.AddHsSqlAgentCore(new HsSqlAgentServiceOptions());

        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IAuthService));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(Microsoft.AspNetCore.Authorization.IAuthorizationPolicyProvider));
    }

    [Fact]
    public void AddHsSqlAgentRuntime_DoesNotRequireAdminStoreOrSecrets()
    {
        var services = new ServiceCollection();
        var builder = services.AddHsSqlAgentCore(new HsSqlAgentServiceOptions());

        builder.AddHsSqlAgentRuntime(options => options.SecretProtection = Common.Services.TestSecrets.Create());

        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IAuthService));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(Admin.Service.Data.AdminContext));
    }

    [Fact]
    public void AddHsSqlAgentAdminStore_DoesNotInstallBuiltInIdentityPersistence()
    {
        var services = new ServiceCollection();

        services.AddHsSqlAgentCore(CreateOptions())
            .AddHsSqlAgentAdminStore();

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(Admin.Service.Data.AdminContext));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(AuthContext));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IAuthContext));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMemberService));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IRoleService));
    }

    [Fact]
    public void AddHsSqlAgentMcp_DoesNotImplicitlyInstallBuiltInUserAuthentication()
    {
        var services = new ServiceCollection();
        var options = CreateOptions();

        services.AddHsSqlAgentCore(options)
            .AddHsSqlAgentMcp();

        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IAuthService));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(AuthContext));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IAuthContext));
    }

    [Fact]
    public void AddHsSqlAgentHostAuthorization_DoesNotInstallBuiltInIdentityPersistence()
    {
        var services = new ServiceCollection();

        services.AddHsSqlAgentCore(CreateOptions())
            .AddHsSqlAgentHostAuthorization("Host.SqlAgentAdmin")
            .AddHsSqlAgentAdminApi();

        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(AuthContext));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IAuthContext));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IAuthService));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IMemberService));
        Assert.DoesNotContain(services, descriptor => descriptor.ServiceType == typeof(IRoleService));
    }

    [Fact]
    public void AddHsSqlAgentBuiltInAuth_InstallsIdentityPersistence()
    {
        var services = new ServiceCollection();

        services.AddHsSqlAgentCore(CreateOptions())
            .AddHsSqlAgentBuiltInAuth();

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(AuthContext));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IAuthContext));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IAuthService));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IMemberService));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IRoleService));
    }

    [Fact]
    public void AddHsSqlAgent_RemainsTheFullCompatibilityPreset()
    {
        var services = new ServiceCollection();
        var options = CreateOptions();

        services.AddHsSqlAgent(options);

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(IAuthService));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(AuthContext));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(Admin.Service.Data.AdminContext));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SigningSecrets_RejectReuseRegardlessOfRegistrationOrder(bool authFirst)
    {
        var options = CreateOptions();
        options.JwtSecretKey = options.HmacSecretKey;
        var services = new ServiceCollection();
        var builder = services.AddHsSqlAgentCore(options);
        if (authFirst) builder.AddHsSqlAgentBuiltInAuth();
        else builder.AddHsSqlAgentMcp();

        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            if (authFirst) builder.AddHsSqlAgentMcp();
            else builder.AddHsSqlAgentBuiltInAuth();
        });
        Assert.DoesNotContain(options.HmacSecretKey, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SigningSecrets_RejectReuseOfRetainedProtectionMaterial(bool auth)
    {
        var options = CreateOptions();
        var raw = new string('r', 32);
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(raw));
        options.SecretProtection.DatabasePasswords.Keys.Add("retired", encoded);
        if (auth) options.JwtSecretKey = raw;
        else options.HmacSecretKey = encoded;

        var builder = new ServiceCollection().AddHsSqlAgentCore(options);
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            if (auth) builder.AddHsSqlAgentBuiltInAuth();
            else builder.AddHsSqlAgentMcp();
        });
        Assert.DoesNotContain(raw, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(encoded, error.Message, StringComparison.Ordinal);
    }

    private static HsSqlAgentServiceOptions CreateOptions() => new()
    {
        AdminConnectionString = "Data Source=:memory:",
        SecretProtection = Common.Services.TestSecrets.Create(),
        HmacSecretKey = "test-hmac-key-that-is-at-least-32-bytes",
        JwtSecretKey = "test-jwt-key-that-is-at-least-32-bytes"
    };
}
