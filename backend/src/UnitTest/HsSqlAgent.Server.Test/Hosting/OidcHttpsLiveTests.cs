using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Extensions;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlAgent.Test.Providers;
using Xunit;

namespace HsSqlAgent.Server.Test.Hosting;

public sealed class OidcHttpsFixture : IAsyncLifetime
{
    private readonly TlsFixtureCertificates _certificates = new();
    private X509Certificate2? _serverCertificate;
    private WebApplication? _app;
    private int _redirectTargetHits;
    internal string Https { get; private set; } = "";
    internal string Http { get; private set; } = "";
    internal int RedirectTargetHits => Volatile.Read(ref _redirectTargetHits);

    public async ValueTask InitializeAsync()
    {
        var certificate = X509Certificate2.CreateFromPemFile(_certificates.ServerCertificate, _certificates.ServerKey);
        _serverCertificate = certificate;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate));
        });
        _app = builder.Build();
        _app.MapGet("/probe", (HttpContext context) => context.Request.IsHttps ? "https" : "http");
        _app.MapPost("/redirect", () => Results.Redirect(Http + "/target", preserveMethod: true));
        _app.MapPost("/target", () =>
        {
            Interlocked.Increment(ref _redirectTargetHits);
            return Results.Ok();
        });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await _app.StartAsync(deadline.Token);
        Https = _app.Urls.Single(url => url.StartsWith("https://", StringComparison.Ordinal))
            .Replace("127.0.0.1", "localhost", StringComparison.Ordinal);
        Http = _app.Urls.Single(url => url.StartsWith("http://", StringComparison.Ordinal));
    }

    internal async Task WithTrustAsync(Func<Task> action)
    {
        using var root = X509Certificate2.CreateFromPem(File.ReadAllText(_certificates.TrustedRoot));
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(root);
        try { await action(); }
        finally { store.Remove(root); }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_app is not null) await _app.DisposeAsync();
        }
        finally
        {
            _serverCertificate?.Dispose();
            _certificates.Dispose();
        }
    }
}

// CurrentUser certificate trust is shared by processes under this test account.
[CollectionDefinition("OIDC TLS trust", DisableParallelization = true)]
public sealed class OidcTlsTrustCollection { }

[Collection("OIDC TLS trust")]
public sealed class OidcHttpsLiveTests(OidcHttpsFixture fixture) : IClassFixture<OidcHttpsFixture>
{
    [Fact]
    public Task Backchannel_AcceptsTrustedHttps() =>
        fixture.WithTrustAsync(VerifyTrustedAsync);

    [Fact]
    public async Task Backchannel_RejectsUntrustedCertificate()
    {
        await fixture.WithTrustAsync(VerifyTrustedAsync);
        using var services = CreateServices();
        using var client = Backchannel(services);
        await RejectCertificateAsync(client, fixture.Https);
    }

    [Fact]
    public Task Backchannel_RejectsWrongServerIdentity() =>
        fixture.WithTrustAsync(async () =>
        {
            await VerifyTrustedAsync();
            using var services = CreateServices();
            using var client = Backchannel(services);
            await RejectCertificateAsync(client, fixture.Https.Replace("localhost", "127.0.0.1", StringComparison.Ordinal));
        });

    [Fact]
    public Task Backchannel_DoesNotForwardPostToPlaintextRedirect() =>
        fixture.WithTrustAsync(async () =>
        {
            var ct = TestContext.Current.CancellationToken;
            await VerifyTrustedAsync();
            using var control = new HttpClient();
            using var controlBody = new StringContent("fixture-only");
            using var controlResponse = await control.PostAsync(fixture.Http + "/target", controlBody, ct);
            controlResponse.EnsureSuccessStatusCode();
            var before = fixture.RedirectTargetHits;
            using var services = CreateServices();
            using var client = Backchannel(services);
            using var body = new StringContent("fixture-only");
            var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
                client.PostAsync(fixture.Https + "/redirect", body, ct));
            Assert.Contains("redirects are not permitted", error.Message);
            Assert.Equal(before, fixture.RedirectTargetHits);
        });

    private async Task VerifyTrustedAsync()
    {
        using var services = CreateServices();
        using var client = Backchannel(services);
        Assert.Equal("https", await client.GetStringAsync(fixture.Https + "/probe", TestContext.Current.CancellationToken));
    }

    private static async Task RejectCertificateAsync(HttpClient client, string url)
    {
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync(url + "/probe", TestContext.Current.CancellationToken));
        Assert.IsType<AuthenticationException>(error.InnerException);
    }

    private ServiceProvider CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHsSqlAgentCore()
            .AddHsSqlAgentRuntime(options => options.SecretProtection = Common.Services.TestSecrets.Create())
            .AddHsSqlAgentBuiltInAuth(options =>
            {
                options.Jwt.SecretKey = new string('J', 64);
                options.EnterpriseIdentity.OidcEnabled = true;
                options.EnterpriseIdentity.Authority = fixture.Https;
                options.EnterpriseIdentity.ClientId = "test-client";
                options.EnterpriseIdentity.RequireHttpsMetadata = true;
            });
        return services.BuildServiceProvider();
    }

    private static HttpClient Backchannel(ServiceProvider services) =>
        services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(HsSqlAgentAuthenticationSchemes.Oidc).Backchannel;
}
