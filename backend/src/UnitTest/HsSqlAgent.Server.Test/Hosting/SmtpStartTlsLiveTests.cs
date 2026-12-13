using System.Net;
using System.Net.Mail;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Auth.Service.Data;
using Auth.Service.Data.Entites;
using Auth.Service.Models;
using Auth.Service.Services;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SqlAgent.Test.Providers;
using Xunit;

namespace HsSqlAgent.Server.Test.Hosting;

public sealed class SmtpStartTlsFixture : IAsyncLifetime
{
    private readonly TlsFixtureCertificates _certificates = new();
    private IContainer? _secure;
    private IContainer? _plaintext;

    public async ValueTask InitializeAsync()
    {
        // Two fixed server policies, shared by every case in this fixture.
        _secure = BuildServer(true).Build();
        _plaintext = BuildServer(false).Build();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await Task.WhenAll(_secure.StartAsync(deadline.Token), _plaintext.StartAsync(deadline.Token));
    }

    private ContainerBuilder BuildServer(bool secure)
    {
        var builder = new ContainerBuilder("axllent/mailpit:v1.35.0")
            .WithPortBinding(1025, true)
            .WithPortBinding(8025, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(1025)
                .UntilInternalTcpPortIsAvailable(8025));
        return secure
            ? builder.WithResourceMapping(FilePath.Of(_certificates.ServerCertificate), FilePath.Of("/tmp/hsql-server.pem"))
                .WithResourceMapping(FilePath.Of(_certificates.ServerKey), FilePath.Of("/tmp/hsql-server.key"),
                    fileMode: UnixFileModes.UserRead | UnixFileModes.UserWrite)
                .WithEnvironment("MP_SMTP_TLS_CERT", "/tmp/hsql-server.pem")
                .WithEnvironment("MP_SMTP_TLS_KEY", "/tmp/hsql-server.key")
                .WithEnvironment("MP_SMTP_REQUIRE_STARTTLS", "true")
            : builder;
    }

    private IContainer Server(bool plaintext) =>
        (plaintext ? _plaintext : _secure) ?? throw new InvalidOperationException("SMTP fixture not initialized.");

    internal int SmtpPort(bool plaintext) => Server(plaintext).GetMappedPublicPort(1025);

    internal async Task<string?> FindMessageAsync(string recipient, bool plaintext, CancellationToken ct)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var url = $"http://localhost:{Server(plaintext).GetMappedPublicPort(8025)}/view/latest.txt?query="
            + Uri.EscapeDataString("to:" + recipient);
        using var response = await client.GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(ct);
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
            if (_secure is not null) await _secure.DisposeAsync();
        }
        finally
        {
            try
            {
                if (_plaintext is not null) await _plaintext.DisposeAsync();
            }
            finally { _certificates.Dispose(); }
        }
    }
}

// Temporary CurrentUser trust is shared with other processes on this account.
[CollectionDefinition("SMTP TLS trust", DisableParallelization = true)]
public sealed class SmtpTlsTrustCollection { }

[Collection("SMTP TLS trust")]
public sealed class SmtpStartTlsLiveTests(SmtpStartTlsFixture fixture) : IClassFixture<SmtpStartTlsFixture>
{
    private const string ResetUrl = "https://admin.example.test/reset-password";

    [Fact]
    public Task PasswordReset_DeliversOverRequiredStartTls() =>
        fixture.WithTrustAsync(() => VerifyDeliveryAsync());

    [Fact]
    public async Task PasswordReset_RejectsUntrustedCertificate()
    {
        await fixture.WithTrustAsync(() => VerifyDeliveryAsync());
        await RejectCertificateAsync("localhost");
    }

    [Fact]
    public Task PasswordReset_RejectsWrongServerIdentity() =>
        fixture.WithTrustAsync(async () =>
        {
            await VerifyDeliveryAsync();
            await RejectCertificateAsync("127.0.0.1");
        });

    [Fact]
    public async Task PasswordReset_DoesNotDowngradeToPlaintext()
    {
        await VerifyDeliveryAsync(plaintext: true);
        var ct = TestContext.Current.CancellationToken;
        var recipient = NewRecipient();
        var error = await Assert.ThrowsAsync<SmtpException>(() =>
            RequestAsync(recipient, "localhost", plaintext: true, strict: true, ct: ct));
        Assert.Contains("Server does not support secure connections", error.ToString(), StringComparison.Ordinal);
        Assert.Null(await fixture.FindMessageAsync(recipient, plaintext: true, ct: ct));
    }

    private async Task VerifyDeliveryAsync(bool plaintext = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var recipient = NewRecipient();
        await RequestAsync(recipient, "localhost", plaintext, strict: !plaintext, ct: ct);
        var body = await fixture.FindMessageAsync(recipient, plaintext, ct);
        Assert.NotNull(body);
        Assert.Matches(@"https://admin\.example\.test/reset-password\?token=[A-Za-z0-9_-]{43}", body);
    }

    private async Task RejectCertificateAsync(string host)
    {
        var ct = TestContext.Current.CancellationToken;
        var recipient = NewRecipient();
        var error = await Assert.ThrowsAsync<SmtpException>(() =>
            RequestAsync(recipient, host, plaintext: false, strict: true, ct: ct));
        Assert.True(HasAuthenticationFailure(error), "Expected native certificate rejection, not a generic SMTP failure.");
        Assert.Null(await fixture.FindMessageAsync(recipient, plaintext: false, ct: ct));
    }

    private static bool HasAuthenticationFailure(Exception? error) =>
        error is AuthenticationException ||
        error?.InnerException is { } inner && HasAuthenticationFailure(inner);

    private static string NewRecipient() => "reset-" + Guid.NewGuid().ToString("N") + "@example.test";

    private async Task RequestAsync(string recipient, string host, bool plaintext, bool strict, CancellationToken ct)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var context = new AuthContext(new DbContextOptionsBuilder<AuthContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync(ct);
        context.Members.Add(new Member
        {
            Username = recipient,
            Mail = recipient,
            NormalizedMail = recipient.ToUpperInvariant(),
            PasswordHash = "fixture-only"
        });
        await context.SaveChangesAsync(ct);
        var service = new PasswordResetService(context, Options.Create(new PasswordResetSettings
        {
            BaseUrl = ResetUrl,
            SmtpHost = host,
            SmtpPort = fixture.SmtpPort(plaintext),
            SmtpFrom = "sender@example.test",
            SmtpEnableSsl = strict,
            RequireSecureTransport = strict
        }));
        await service.RequestAsync(new ForgotPasswordRequest { Email = recipient }, ct);
    }
}
