using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using HsSqlAgent.Server.Authorization;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace HsSqlAgent.Server.Test.Extensions;

public sealed class ExternalMountContractTests
{
    [Fact]
    public void ExternalPathBase_IsExplicitLiteralAndImmutable()
    {
        var registration = new ServiceCollection().AddHsSqlAgentCore().WithMountPath("/sql-agent");
        foreach (var invalid in new[] { "/", "//gateway", "/gateway/", "/a/../b", "/a%2fb" })
            Assert.Throws<ArgumentException>(() => registration.WithExternalPathBase(invalid));
        registration.WithExternalPathBase("/gateway");
        Assert.Throws<InvalidOperationException>(() => registration.WithExternalPathBase("/other"));
        Assert.Equal("/gateway/sql-agent", registration.PublicMountPrefix);
    }

    [Fact]
    public void Oidc_UsesInternalCallbackAndPublicFrontendAndCookiePaths()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var hs = services.AddHsSqlAgentCore(Options()).WithMountPath("/sql-agent").WithExternalPathBase("/gateway");
        hs.AddHsSqlAgentBuiltInAuth(options =>
        {
            options.EnterpriseIdentity.OidcEnabled = true;
            options.EnterpriseIdentity.Authority = "https://identity.example.test";
            options.EnterpriseIdentity.ClientId = "sql-agent";
        });
        using var provider = services.BuildServiceProvider();
        var oidc = provider.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(HsSqlAgentAuthenticationSchemes.Oidc);
        var cookie = provider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(HsSqlAgentAuthenticationSchemes.ExternalCookie);
        var identity = provider.GetRequiredService<IOptions<Auth.Service.Models.EnterpriseIdentitySettings>>().Value;
        Assert.Equal("/sql-agent/api/auth/oidc/signin", oidc.CallbackPath.Value);
        Assert.Equal("/gateway/sql-agent/api/auth/oidc", cookie.Cookie.Path);
        Assert.Equal("/gateway/sql-agent/sso-callback", identity.FrontendCallbackUrl);
        Assert.True(oidc.UsePkce);
        Assert.False(oidc.SaveTokens);
    }

    [Fact]
    public void MountedOidc_RejectsOffMountFrontendCallback()
    {
        foreach (var callback in new[] { "//other.example.test/callback", "https://other.example.test/callback", "/other/sso-callback", "/gateway/sql-agent/sso-callback?code=x" })
        {
            var hs = new ServiceCollection().AddHsSqlAgentCore(Options()).WithMountPath("/sql-agent").WithExternalPathBase("/gateway");
            Assert.Throws<InvalidOperationException>(() => hs.AddHsSqlAgentBuiltInAuth(options =>
            {
                options.EnterpriseIdentity.OidcEnabled = true;
                options.EnterpriseIdentity.Authority = "https://identity.example.test";
                options.EnterpriseIdentity.ClientId = "sql-agent";
                options.EnterpriseIdentity.FrontendCallbackUrl = callback;
            }));
        }
    }

    private static HsSqlAgentServiceOptions Options() => new()
    {
        AdminConnectionString = "Data Source=:memory:",
        SecretProtection = Common.Services.TestSecrets.Create(),
        HmacSecretKey = new string('H', 64),
        JwtSecretKey = new string('J', 64)
    };
}
