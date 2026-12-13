using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace HsSqlAgent.Server.Test.Extensions;

public sealed class AuthOutboundTransportTests
{
    [Theory]
    [InlineData("https://agent.example.test/reset-password", true, true, true)]
    [InlineData("https://agent.example.test/reset-password", false, true, false)]
    [InlineData("http://agent.example.test/reset-password", true, true, false)]
    [InlineData("https://user:secret@agent.example.test/reset-password#fragment", true, false, false)]
    [InlineData("http://localhost:3000/reset-password", false, false, true)]
    public void Smtp_ValidatesTransportBeforeRegistration(string url, bool ssl, bool strict, bool valid)
    {
        var builder = CreateBuilder();
        void Register() => builder.AddHsSqlAgentBuiltInAuth(options =>
        {
            options.Jwt.SecretKey = new string('J', 64);
            options.PasswordReset.SmtpHost = "smtp.example.test";
            options.PasswordReset.SmtpFrom = "reset@example.test";
            options.PasswordReset.SmtpEnableSsl = ssl;
            options.PasswordReset.RequireSecureTransport = strict;
            options.PasswordReset.BaseUrl = url;
        });
        if (valid) Register();
        else Assert.DoesNotContain("secret", Assert.Throws<InvalidOperationException>(Register).Message);
    }

    [Theory]
    [InlineData("http://identity.example.test", true, false)]
    [InlineData("https://user:secret@identity.example.test", true, false)]
    [InlineData("https://identity.example.test", true, true)]
    [InlineData("http://localhost:8080", false, true)]
    public void Oidc_ValidatesAuthorityAtRegistration(string authority, bool strict, bool valid)
    {
        var builder = CreateBuilder();
        void Register() => builder.AddHsSqlAgentBuiltInAuth(options =>
        {
            options.Jwt.SecretKey = new string('J', 64);
            options.EnterpriseIdentity.OidcEnabled = true;
            options.EnterpriseIdentity.Authority = authority;
            options.EnterpriseIdentity.ClientId = "test-client";
            options.EnterpriseIdentity.RequireHttpsMetadata = strict;
        });
        if (valid) Register();
        else Assert.DoesNotContain("secret", Assert.Throws<InvalidOperationException>(Register).Message);
    }

    [Fact]
    public async Task Oidc_StrictBackchannelRejectsHttpBeforeNetworkAccess()
    {
        using var services = CreateOidcServices();
        var options = services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(HsSqlAgentAuthenticationSchemes.Oidc);
        Assert.True(options.UsePkce);
        Assert.False(options.SaveTokens);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            options.Backchannel.GetAsync("http://127.0.0.1:1/token", TestContext.Current.CancellationToken));
        Assert.Contains("HTTPS", error.Message);
    }

    [Theory]
    [InlineData("http://identity.example.test/authorize", false)]
    [InlineData("https://identity.example.test/authorize", true)]
    public async Task Oidc_StrictAuthorizationRedirectRequiresHttps(string endpoint, bool valid)
    {
        using var services = CreateOidcServices();
        var options = services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(HsSqlAgentAuthenticationSchemes.Oidc);
        var context = new RedirectContext(new DefaultHttpContext(),
            new AuthenticationScheme(HsSqlAgentAuthenticationSchemes.Oidc, null, typeof(OpenIdConnectHandler)),
            options, new AuthenticationProperties())
        {
            ProtocolMessage = new Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectMessage { IssuerAddress = endpoint }
        };
        if (valid) await options.Events.RedirectToIdentityProvider(context);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => options.Events.RedirectToIdentityProvider(context));
    }

    private static HsSqlAgentRegistrationBuilder CreateBuilder() =>
        new ServiceCollection().AddHsSqlAgentCore()
            .AddHsSqlAgentRuntime(options => options.SecretProtection = Common.Services.TestSecrets.Create());

    private static ServiceProvider CreateOidcServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHsSqlAgentCore()
            .AddHsSqlAgentRuntime(options => options.SecretProtection = Common.Services.TestSecrets.Create())
            .AddHsSqlAgentBuiltInAuth(options =>
            {
                options.Jwt.SecretKey = new string('J', 64);
                options.EnterpriseIdentity.OidcEnabled = true;
                options.EnterpriseIdentity.Authority = "https://identity.example.test";
                options.EnterpriseIdentity.ClientId = "test-client";
            });
        return services.BuildServiceProvider();
    }
}
