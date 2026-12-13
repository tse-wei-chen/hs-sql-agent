using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using HsSqlAgent.Approvals;
using HsSqlAgent.Approvals.Webhook;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SqlAgent.Test.Providers;
using Xunit;

namespace HsSqlAgent.Server.Test.Approvals;

public sealed class WebhookHttpsFixture : IAsyncLifetime
{
    internal const string Secret = "fixture-webhook-secret-at-least-32-bytes";
    private readonly TlsFixtureCertificates _certificates = new();
    private X509Certificate2? _certificate;
    private WebApplication? _app;
    private int _targetHits;
    internal string Https { get; private set; } = "";
    internal string Http { get; private set; } = "";
    internal int TargetHits => Volatile.Read(ref _targetHits);

    public async ValueTask InitializeAsync()
    {
        var certificate = X509Certificate2.CreateFromPemFile(_certificates.ServerCertificate, _certificates.ServerKey);
        _certificate = certificate;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate));
        });
        _app = builder.Build();
        _app.MapPost("/approval", async Task<IResult> (HttpContext context) =>
        {
            using var buffer = new MemoryStream();
            await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
            var body = buffer.ToArray();
            var headers = context.Request.Headers;
            if (!context.Request.IsHttps ||
                headers[WebhookApprovalHeaders.Event].ToString() != WebhookApprovalEvents.ApprovalRequested ||
                !long.TryParse(headers[WebhookApprovalHeaders.Timestamp].ToString(), out var timestamp) ||
                !WebhookApprovalSignature.Verify(Secret, WebhookApprovalEvents.ApprovalRequested, timestamp,
                    body, headers[WebhookApprovalHeaders.Signature].ToString()))
                return Results.Unauthorized();

            var envelope = JsonSerializer.Deserialize<WebhookApprovalRequestEnvelope>(body,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (envelope?.Request.RequestId != "live-request" ||
                envelope.Request.ApprovalFingerprint != new string('a', 64) ||
                envelope.CallbackUrl != "https://sql-agent.example.test/callback")
                return Results.BadRequest();

            return Results.Json(new { externalReference = "LIVE-42" }, statusCode: 202);
        });
        _app.MapPost("/redirect-http", () => Results.Redirect(Http + "/target", preserveMethod: true));
        _app.MapPost("/redirect-https", () => Results.Redirect(Https + "/target", preserveMethod: true));
        _app.MapPost("/target", () =>
        {
            Interlocked.Increment(ref _targetHits);
            return Results.Json(new { externalReference = "unexpected-redirect" }, statusCode: 202);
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
            _certificate?.Dispose();
            _certificates.Dispose();
        }
    }
}

// The ephemeral CA is temporarily trusted by other processes under this user.
[CollectionDefinition("Webhook TLS trust", DisableParallelization = true)]
public sealed class WebhookTlsTrustCollection { }

[Collection("Webhook TLS trust")]
public sealed class WebhookHttpsLiveTests(WebhookHttpsFixture fixture) : IClassFixture<WebhookHttpsFixture>
{
    [Fact]
    public Task Provider_DeliversSignedRequestOverTrustedHttps() =>
        fixture.WithTrustAsync(VerifyTrustedAsync);

    [Fact]
    public async Task Provider_RejectsUntrustedCertificate()
    {
        await fixture.WithTrustAsync(VerifyTrustedAsync);
        await RejectCertificateAsync(fixture.Https);
    }

    [Fact]
    public Task Provider_RejectsWrongServerIdentity() =>
        fixture.WithTrustAsync(async () =>
        {
            await VerifyTrustedAsync();
            await RejectCertificateAsync(fixture.Https.Replace("localhost", "127.0.0.1", StringComparison.Ordinal));
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Provider_DoesNotFollowRedirect(bool plaintext) =>
        fixture.WithTrustAsync(async () =>
        {
            await VerifyTrustedAsync();
            var ct = TestContext.Current.CancellationToken;
            using var control = new HttpClient();
            using var body = new StringContent("fixture-only");
            using var response = await control.PostAsync((plaintext ? fixture.Http : fixture.Https) + "/target", body, ct);
            response.EnsureSuccessStatusCode();
            var before = fixture.TargetHits;
            var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
                RequestAsync(fixture.Https + (plaintext ? "/redirect-http" : "/redirect-https")));
            Assert.Equal(HttpStatusCode.TemporaryRedirect, error.StatusCode);
            Assert.Equal(before, fixture.TargetHits);
        });

    private async Task VerifyTrustedAsync()
    {
        var result = await RequestAsync(fixture.Https + "/approval");
        Assert.Equal(DmlApprovalDecision.Pending, result.Decision);
        Assert.Equal("LIVE-42", result.ExternalReference);
    }

    private async Task RejectCertificateAsync(string url)
    {
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => RequestAsync(url + "/approval"));
        Assert.IsType<AuthenticationException>(error.InnerException);
    }

    private static async Task<DmlApprovalResult> RequestAsync(string endpoint)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHsSqlAgentWebhookApproval(options =>
        {
            options.Endpoint = new Uri(endpoint);
            options.CallbackUrl = new Uri("https://sql-agent.example.test/callback");
            options.SigningSecret = WebhookHttpsFixture.Secret;
            options.RequestTimeout = TimeSpan.FromSeconds(10);
        });
        using var provider = services.BuildServiceProvider();
        var request = new DmlApprovalRequest(
            "live-request", "fixture-only", "mcp-key:1", "db-management:2", "Postgres", "fixture-db",
            [new DmlApprovalStatement(0, "delete", "orders", 1, "[{\"id\":42}]")],
            1, new string('a', 64), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5),
            DateTimeOffset.UtcNow.AddHours(1));
        return await provider.GetRequiredService<IDmlApprovalProvider>()
            .RequestApprovalAsync(request, TestContext.Current.CancellationToken);
    }
}
