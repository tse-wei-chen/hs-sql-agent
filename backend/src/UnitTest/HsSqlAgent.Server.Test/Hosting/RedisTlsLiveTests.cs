using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Common.Interfaces;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using HsSqlAgent.Server.Extensions;
using Microsoft.Extensions.DependencyInjection;
using SqlAgent.Test.Providers;
using StackExchange.Redis;
using Xunit;

namespace HsSqlAgent.Server.Test.Hosting;

public sealed class RedisTlsFixture : IAsyncLifetime
{
    private TlsFixtureCertificates? _certificates;
    private IContainer? _container;
    private TlsFixtureCertificates Certificates => _certificates ?? throw new InvalidOperationException("TLS fixture not initialized.");

    public async ValueTask InitializeAsync()
    {
        _certificates = new TlsFixtureCertificates();
        _container = new ContainerBuilder("redis:7.4-alpine")
            .WithResourceMapping(FilePath.Of(Certificates.ServerCertificate), FilePath.Of("/tmp/hsql-server.pem"), uid: 999)
            .WithResourceMapping(FilePath.Of(Certificates.ServerKey), FilePath.Of("/tmp/hsql-server.key"), uid: 999,
                fileMode: UnixFileModes.UserRead | UnixFileModes.UserWrite)
            .WithResourceMapping(FilePath.Of(Certificates.TrustedRoot), FilePath.Of("/tmp/hsql-root.pem"), uid: 999)
            // Separate native TLS and plaintext listeners on the same isolated
            // fixture. The plaintext listener exists only for a downgrade control.
            .WithCommand("redis-server", "--port", "6379", "--tls-port", "6380",
                "--tls-cert-file", "/tmp/hsql-server.pem", "--tls-key-file", "/tmp/hsql-server.key",
                "--tls-ca-cert-file", "/tmp/hsql-root.pem", "--tls-auth-clients", "no",
                "--save", "", "--appendonly", "no")
            .WithPortBinding(6379, true)
            .WithPortBinding(6380, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(6379)
                .UntilInternalTcpPortIsAvailable(6380))
            .Build();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await _container.StartAsync(deadline.Token);
    }

    internal string ConnectionString(bool plaintextPort = false, bool tls = true, bool wrongHost = false)
    {
        var container = _container ?? throw new InvalidOperationException("Redis fixture not initialized.");
        var endpoint = "localhost:" + container.GetMappedPublicPort(plaintextPort ? 6379 : 6380);
        return endpoint + ",ssl=" + (tls ? "true" : "false") +
            (tls ? ",sslHost=" + (wrongHost ? "wrong.example.test" : "localhost") : "") +
            ",connectTimeout=1500,connectRetry=0,asyncTimeout=1500,syncTimeout=1500";
    }

    internal async Task WithTrustAsync(Func<Task> action)
    {
        using var root = X509Certificate2.CreateFromPem(File.ReadAllText(Certificates.TrustedRoot));
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        store.Add(root);
        try
        {
            await action();
        }
        finally
        {
            store.Remove(root);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_container is not null) await _container.DisposeAsync();
        }
        finally
        {
            _certificates?.Dispose();
        }
    }
}

// The ephemeral root is temporarily visible to processes under the CI user.
[CollectionDefinition("Redis TLS trust", DisableParallelization = true)]
public sealed class RedisTlsTrustCollection { }

[Collection("Redis TLS trust")]
public sealed class RedisTlsLiveTests(RedisTlsFixture fixture) : IClassFixture<RedisTlsFixture>
{
    [Fact]
    public Task StrictRuntime_TrustedTlsCacheRoundTrips() =>
        fixture.WithTrustAsync(() => RoundTripAsync(fixture.ConnectionString()));

    [Fact]
    public async Task StrictRuntime_RejectsUntrustedServer()
    {
        await fixture.WithTrustAsync(() => RoundTripAsync(fixture.ConnectionString()));
        await RejectAsync(fixture.ConnectionString(), certificateFailure: true);
    }

    [Fact]
    public Task StrictRuntime_RejectsWrongServerIdentity() =>
        fixture.WithTrustAsync(async () =>
        {
            await RoundTripAsync(fixture.ConnectionString());
            await RejectAsync(fixture.ConnectionString(wrongHost: true), certificateFailure: true);
        });

    [Fact]
    public async Task StrictRuntime_DoesNotDowngradeToHealthyPlaintextListener()
    {
        var ct = TestContext.Current.CancellationToken;
        var key = Guid.NewGuid().ToString("N");
        await using var control = BuildServices(fixture.ConnectionString(plaintextPort: true, tls: false), requireTls: false);
        var cache = control.GetRequiredService<ICacheService>();
        await cache.SetAsync(key, "control", cancellationToken: ct);
        Assert.Equal("control", await cache.GetAsync<string>(key, ct));
        await RejectAsync(fixture.ConnectionString(plaintextPort: true), certificateFailure: false, key: key);
        Assert.Equal("control", await cache.GetAsync<string>(key, ct));
        await cache.RemoveAsync(key, ct);
    }

    private static async Task RoundTripAsync(string connectionString)
    {
        var ct = TestContext.Current.CancellationToken;
        var key = Guid.NewGuid().ToString("N");
        await using var services = BuildServices(connectionString);
        var cache = services.GetRequiredService<ICacheService>();
        await cache.SetAsync(key, "encrypted", cancellationToken: ct);
        Assert.Equal("encrypted", await cache.GetAsync<string>(key, ct));
        await cache.RemoveAsync(key, ct);
        Assert.Null(await cache.GetAsync<string>(key, ct));
    }

    private static async Task RejectAsync(string connectionString, bool certificateFailure, string? key = null)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var services = BuildServices(connectionString);
        var cache = services.GetRequiredService<ICacheService>();
        var error = await Record.ExceptionAsync(() => cache.SetAsync(key ?? Guid.NewGuid().ToString("N"), "must-not-write", cancellationToken: ct));
        Assert.True(error is RedisConnectionException or RedisTimeoutException, error?.ToString());
        if (certificateFailure)
            Assert.True(HasAuthenticationFailure(error), "Expected TLS certificate rejection, not a generic timeout.");
    }

    private static bool HasAuthenticationFailure(Exception? error) =>
        error is AuthenticationException ||
        error is AggregateException aggregate && aggregate.InnerExceptions.Any(HasAuthenticationFailure) ||
        error?.InnerException is { } inner && HasAuthenticationFailure(inner);

    private static ServiceProvider BuildServices(string connectionString, bool requireTls = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHsSqlAgentCore().AddHsSqlAgentRuntime(options =>
        {
            options.SecretProtection = Common.Services.TestSecrets.Create();
            options.RequireRedisTls = requireTls;
            options.Cache.Provider = "Redis";
            options.Cache.ConnectionString = connectionString;
        });
        return services.BuildServiceProvider();
    }
}
