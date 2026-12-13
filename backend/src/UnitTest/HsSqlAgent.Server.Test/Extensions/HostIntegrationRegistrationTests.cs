using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using System.Security.Claims;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace HsSqlAgent.Server.Test.Extensions;

public class HostIntegrationRegistrationTests
{
    [Fact]
    public void AddHsSqlAgentAdminStore_BuildsFromMinimalHostWithoutMissingHttpContextAccessor()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // A WebApplicationBuilder supplies IConfiguration. Model that normal
        // host-owned service without bootstrapping a standalone HsSqlAgent app.
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddHsSqlAgentCore(CreateOptions())
            .AddHsSqlAgentAdminStore();

        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        Assert.NotNull(provider.GetRequiredService<IHttpContextAccessor>());
    }

    [Fact]
    public void AddHsSqlAgentAdminStore_PreservesExistingHostHttpContextAccessor()
    {
        var services = new ServiceCollection();
        var hostAccessor = new HttpContextAccessor();
        services.AddSingleton<IHttpContextAccessor>(hostAccessor);
        services.AddHsSqlAgentCore(CreateOptions())
            .AddHsSqlAgentAdminStore();

        using var provider = services.BuildServiceProvider();
        Assert.Same(hostAccessor, provider.GetRequiredService<IHttpContextAccessor>());
    }

    [Fact]
    public void AddHsSqlAgentBuiltInAuth_PreservesHostDefaultsPolicyProviderAndDataProtection()
    {
        var services = new ServiceCollection();
        var hostDefaultPolicy = new AuthorizationPolicyBuilder()
            .RequireClaim("host-user", "true")
            .Build();

        services.AddAuthentication(authentication =>
        {
            authentication.DefaultScheme = "Host.Scheme";
            authentication.DefaultAuthenticateScheme = "Host.Authenticate";
            authentication.DefaultChallengeScheme = "Host.Challenge";
        });
        services.AddAuthorizationBuilder().SetDefaultPolicy(hostDefaultPolicy);
        services.AddSingleton<IAuthorizationPolicyProvider, HostPolicyProvider>();
        services.AddDataProtection().SetApplicationName("Host.Application");

        services.AddHsSqlAgentCore(CreateOptions())
            .AddHsSqlAgentBuiltInAuth();

        using var provider = services.BuildServiceProvider();
        var authentication = provider.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        Assert.Equal("Host.Scheme", authentication.DefaultScheme);
        Assert.Equal("Host.Authenticate", authentication.DefaultAuthenticateScheme);
        Assert.Equal("Host.Challenge", authentication.DefaultChallengeScheme);

        var authorization = provider.GetRequiredService<IOptions<AuthorizationOptions>>().Value;
        Assert.Same(hostDefaultPolicy, authorization.DefaultPolicy);
        Assert.IsType<HostPolicyProvider>(provider.GetRequiredService<IAuthorizationPolicyProvider>());

        var dataProtection = provider.GetRequiredService<IOptions<DataProtectionOptions>>().Value;
        Assert.Equal("Host.Application", dataProtection.ApplicationDiscriminator);
    }

    [Fact]
    public async Task AddHsSqlAgentBuiltInAuth_UsesNamespacedSchemesWithoutCreatingDefaults()
    {
        var services = new ServiceCollection();
        services.AddHsSqlAgentCore(CreateOptions())
            .AddHsSqlAgentBuiltInAuth();

        using var provider = services.BuildServiceProvider();
        var authentication = provider.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        Assert.Null(authentication.DefaultScheme);
        Assert.Null(authentication.DefaultAuthenticateScheme);
        Assert.Null(authentication.DefaultChallengeScheme);

        var schemes = provider.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.NotNull(await schemes.GetSchemeAsync(HsSqlAgentAuthenticationSchemes.Bearer));
        Assert.NotNull(await schemes.GetSchemeAsync(HsSqlAgentAuthenticationSchemes.ExternalCookie));
        Assert.Null(await schemes.GetSchemeAsync("Bearer"));
        Assert.Null(await schemes.GetSchemeAsync("ExternalCookie"));
        Assert.Null(await schemes.GetSchemeAsync("oidc"));
    }

    [Fact]
    public void AddHsSqlAgentBuiltInAuth_UsesFiltersInsteadOfStaticAuthorizationPolicies()
    {
        var services = new ServiceCollection();
        services.AddHsSqlAgentCore(CreateOptions())
            .AddHsSqlAgentBuiltInAuth();

        using var provider = services.BuildServiceProvider();
        var authorization = provider.GetRequiredService<IOptions<AuthorizationOptions>>().Value;
        Assert.Null(authorization.GetPolicy(HsSqlAgentAuthorizationPolicies.Access));
        Assert.Null(authorization.GetPolicy(HsSqlAgentAuthorizationPolicies.RefreshToken));
        Assert.Null(authorization.GetPolicy(HsSqlAgentAuthorizationPolicies.MfaChallenge));
        Assert.Null(authorization.GetPolicy(HsSqlAgentAuthorizationPolicies.ExternalLogin));
        Assert.Null(authorization.GetPolicy("__perm__/auth/role.view"));

        using var scope = provider.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IHsSqlAgentPermissionAuthorizer>();
        Assert.Equal(HsSqlAgentAuthenticationSchemes.Bearer, authorizer.AuthenticationScheme);
    }

    [Fact]
    public async Task AddHsSqlAgentHostAuthorization_UsesHostPolicyProviderAndForwardsCanonicalPermissions()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization();
        services.AddSingleton<IAuthorizationPolicyProvider, HostPolicyProvider>();
        services.AddSingleton<IAuthorizationHandler, CanonicalPermissionHandler>();

        services.AddHsSqlAgentCore(CreateOptions())
            .AddHsSqlAgentHostAuthorization(HostPolicyProvider.PolicyName)
            .AddHsSqlAgentAdminApi();

        using var provider = services.BuildServiceProvider();
        Assert.IsType<HostPolicyProvider>(provider.GetRequiredService<IAuthorizationPolicyProvider>());

        using var scope = provider.CreateScope();
        var authorizer = scope.ServiceProvider.GetRequiredService<IHsSqlAgentPermissionAuthorizer>();
        Assert.Null(authorizer.AuthenticationScheme);

        var httpContext = new DefaultHttpContext
        {
            RequestServices = scope.ServiceProvider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "host-user")],
                "Host.Authentication"))
        };

        var authorized = await authorizer.AuthorizeAsync(
            httpContext,
            ["/runtime/db-management.view"],
            TestContext.Current.CancellationToken);

        Assert.True(authorized);
    }

    [Fact]
    public void BuiltInAndHostAuthorizationModes_AreMutuallyExclusive()
    {
        var services = new ServiceCollection();
        var builder = services.AddHsSqlAgentCore(CreateOptions())
            .AddHsSqlAgentHostAuthorization(HostPolicyProvider.PolicyName);

        var error = Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentBuiltInAuth());
        Assert.Contains("mutually exclusive", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuiltInAuth_ProtectedTicketsSurviveRestartAndRejectOtherApplications()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using var first = BuildProtectedAuth(root, "application-a");
            Assert.False(Directory.Exists(root)); // configuration alone must not write keys
            var cookie = first.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.BrowserSession);
            var oidc = first.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.Oidc);
            var ticket = cookie.TicketDataFormat.Protect(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "member")], "test")),
                HsSqlAgentAuthenticationSchemes.BrowserSession));
            var state = oidc.StateDataFormat.Protect(new AuthenticationProperties { RedirectUri = "/safe" });
            var nonce = oidc.StringDataFormat.Protect("nonce");
            using var restarted = BuildProtectedAuth(root, "application-a");
            var restoredCookie = restarted.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.BrowserSession);
            var restoredOidc = restarted.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.Oidc);
            Assert.Equal("member", restoredCookie.TicketDataFormat.Unprotect(ticket)!.Principal.FindFirst("sub")!.Value);
            Assert.Equal("/safe", restoredOidc.StateDataFormat.Unprotect(state)!.RedirectUri);
            Assert.Equal("nonce", restoredOidc.StringDataFormat.Unprotect(nonce));
            Assert.Null(restoredOidc.StringDataFormat.Unprotect(state));
            using var other = BuildProtectedAuth(root, "application-b");
            Assert.Null(other.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.BrowserSession).TicketDataFormat.Unprotect(ticket));
            Assert.Null(other.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.Oidc).StateDataFormat.Unprotect(state));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void BuiltInAuth_CertificateProtectedRingRestartsWithRetainedCertificate()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var keys = Path.Combine(root, "keys");
            var oldPath = Path.Combine(root, "old.pfx");
            var newPath = Path.Combine(root, "new.pfx");
            WriteCertificate(oldPath);
            WriteCertificate(newPath);
            using var first = BuildProtectedAuth(keys, "application", oldPath);
            var provider = first.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.BrowserSession).DataProtectionProvider!;
            var payload = provider.CreateProtector("test-purpose").Protect("secret");
            var keyFiles = Directory.GetFiles(keys, "key-*.xml");
            Assert.NotEmpty(keyFiles);
            Assert.All(keyFiles, file =>
            {
                var xml = XDocument.Load(file);
                Assert.Contains(xml.Descendants(), node => node.Name.LocalName == "encryptedSecret");
                Assert.DoesNotContain(xml.Descendants(), node => node.Name.LocalName == "masterKey");
            });
            // Restore a copy of the actual encrypted XML ring.
            var backup = Path.Combine(root, "restored");
            Directory.CreateDirectory(backup);
            foreach (var file in keyFiles) File.Copy(file, Path.Combine(backup, Path.GetFileName(file)));
            using var rotated = BuildProtectedAuth(backup, "application", newPath, oldPath);
            var rotatedProvider = rotated.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.BrowserSession).DataProtectionProvider!;
            Assert.Equal("secret", rotatedProvider.CreateProtector("test-purpose").Unprotect(payload));
            using var wrong = BuildProtectedAuth(keys, "application", newPath);
            var wrongProvider = wrong.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.BrowserSession).DataProtectionProvider!;
            Assert.ThrowsAny<CryptographicException>(() => wrongProvider.CreateProtector("test-purpose").Unprotect(payload));

            // New ring creation under the replacement certificate must be encrypted too.
            var replacementKeys = Path.Combine(root, "replacement");
            using var replacement = BuildProtectedAuth(replacementKeys, "application", newPath);
            var replacementProvider = replacement.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.BrowserSession).DataProtectionProvider!;
            var newPayload = replacementProvider.CreateProtector("test-purpose").Protect("new-secret");
            var replacementFiles = Directory.GetFiles(replacementKeys, "key-*.xml");
            Assert.NotEmpty(replacementFiles);
            Assert.All(replacementFiles, file => Assert.Contains(XDocument.Load(file).Descendants(),
                node => node.Name.LocalName == "encryptedSecret"));
            using var replacementRestart = BuildProtectedAuth(replacementKeys, "application", newPath);
            Assert.Equal("new-secret", replacementRestart.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.BrowserSession).DataProtectionProvider!
                .CreateProtector("test-purpose").Unprotect(newPayload));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void BuiltInAuth_InvalidConfiguredCertificateDoesNotFallBack()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            using var services = BuildProtectedAuth(root, "application", Path.Combine(root, "missing.pfx"));
            Assert.Throws<InvalidOperationException>(() => services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
                .Get(HsSqlAgentAuthenticationSchemes.BrowserSession));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(SecurityAlgorithms.HmacSha256, false, true)]
    [InlineData(SecurityAlgorithms.HmacSha384, false, false)]
    [InlineData(SecurityAlgorithms.HmacSha256, true, false)]
    public async Task BuiltInAuth_BearerValidationAcceptsOnlyCurrentHs256Key(string algorithm, bool retiredKey, bool accepted)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var options = CreateOptions();
        options.JwtSecretKey = new string('k', 64);
        services.AddHsSqlAgentCore(options).AddHsSqlAgentBuiltInAuth();
        using var provider = services.BuildServiceProvider();
        var bearer = provider.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(HsSqlAgentAuthenticationSchemes.Bearer);
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(retiredKey ? new string('r', 64) : options.JwtSecretKey));
        var token = new JwtSecurityToken(options.JwtIssuer, options.JwtAudience,
            [new Claim(JwtRegisteredClaimNames.Sub, "1")],
            expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: new SigningCredentials(key, algorithm));
        var result = await bearer.TokenHandlers[0].ValidateTokenAsync(
            new JwtSecurityTokenHandler().WriteToken(token), bearer.TokenValidationParameters);
        Assert.Equal(accepted, result.IsValid);
    }

    private static ServiceProvider BuildProtectedAuth(string path, string application, string? cert = null, string? previous = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddHsSqlAgentCore(CreateOptions()).AddHsSqlAgentBuiltInAuth(options =>
        {
            var identity = options.EnterpriseIdentity;
            identity.DataProtectionKeyPath = path;
            identity.DataProtectionApplicationName = application;
            identity.OidcEnabled = true;
            identity.Authority = "https://identity.example.test";
            identity.ClientId = "client";
            if (cert is not null)
                identity.DataProtectionCertificate = new() { Path = cert, Password = "fixture-password" };
            if (previous is not null)
                identity.DataProtectionPreviousCertificates = [new() { Path = previous, Password = "fixture-password" }];
        });
        return services.BuildServiceProvider();
    }

    private static void WriteCertificate(string path)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=Data Protection Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, true));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        File.WriteAllBytes(path, cert.Export(X509ContentType.Pfx, "fixture-password"));
    }

    private static HsSqlAgentServiceOptions CreateOptions() => new()
    {
        AdminConnectionString = "Data Source=:memory:",
        SecretProtection = Common.Services.TestSecrets.Create(),
        HmacSecretKey = "test-hmac-key-that-is-at-least-32-bytes",
        JwtSecretKey = "test-jwt-key-that-is-at-least-32-bytes"
    };

    private sealed class HostPolicyProvider : IAuthorizationPolicyProvider
    {
        public const string PolicyName = "Host.SqlAgentAdmin";

        private static readonly AuthorizationPolicy HostPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .AddRequirements(new CanonicalPermissionRequirement())
            .Build();

        public Task<AuthorizationPolicy> GetDefaultPolicyAsync() => Task.FromResult(HostPolicy);

        public Task<AuthorizationPolicy?> GetFallbackPolicyAsync() => Task.FromResult<AuthorizationPolicy?>(null);

        public Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
            => Task.FromResult<AuthorizationPolicy?>(
                string.Equals(policyName, PolicyName, StringComparison.Ordinal) ? HostPolicy : null);
    }

    private sealed class CanonicalPermissionRequirement : IAuthorizationRequirement;

    private sealed class CanonicalPermissionHandler : AuthorizationHandler<CanonicalPermissionRequirement>
    {
        protected override Task HandleRequirementAsync(
            AuthorizationHandlerContext context,
            CanonicalPermissionRequirement requirement)
        {
            if (context.Resource is HsSqlAgentPermissionResource resource &&
                resource.Permissions.Contains("/runtime/db-management.view", StringComparer.Ordinal))
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }
    }
}
