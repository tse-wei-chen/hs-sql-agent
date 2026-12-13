using Admin.Service.Interfaces;
using Admin.Service.Models;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using HsSqlAgent.Server.Extensions;
using Microsoft.Extensions.DependencyInjection;
using HsSqlAgent.Server.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using StackExchange.Redis;
using Xunit;

namespace HsSqlAgent.Server.Test.Services;

public sealed class RedisIndependentPrimariesFixture : IAsyncLifetime
{
    private readonly IContainer _primaryA = CreatePrimary();
    private readonly IContainer _primaryB = CreatePrimary();

    private static IContainer CreatePrimary() => new ContainerBuilder("redis:7-alpine")
        .WithPortBinding(6379, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(6379))
        .Build();

    public string EndpointA => Endpoint(_primaryA);
    public string EndpointB => Endpoint(_primaryB);

    private static string Endpoint(IContainer primary) =>
        primary.Hostname + ":" + primary.GetMappedPublicPort(6379) +
        ",abortConnect=false,connectTimeout=1000,asyncTimeout=1000,syncTimeout=1000";

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await _primaryA.StartAsync(ct);
        await _primaryB.StartAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _primaryB.DisposeAsync();
        await _primaryA.DisposeAsync();
    }
}

/// <summary>
/// Verify physical ownership boundaries across two independent Redis primaries.
/// Independent primaries are not a quorum lease coordinator (#575).
/// </summary>
public sealed class RedisIndependentPrimariesTestcontainersTests(RedisIndependentPrimariesFixture fixture)
    : IClassFixture<RedisIndependentPrimariesFixture>
{
    [Fact]
    public async Task SplitBrainRedisPrimariesCannotProveGlobalSqlConcurrencyCeiling()
    {
        var ct = TestContext.Current.CancellationToken;
        var endpointA = fixture.EndpointA;
        var endpointB = fixture.EndpointB;
        Assert.NotEqual(endpointA, endpointB);
        var key = "hsql:negative-split-brain:" + Guid.NewGuid().ToString("N");
        var state = new Mock<ISecurityPolicyRuntimeState>();
        state.Setup(x => x.GetCurrent()).Returns(
            new SecurityPolicyModel { MaxConcurrentSql = 1 });
        var logger = NullLogger<RedisSqlExecutionConcurrencyLimiter>.Instance;

        await using var witnessA = await ConnectionMultiplexer.ConnectAsync(endpointA);
        await using var witnessB = await ConnectionMultiplexer.ConnectAsync(endpointB);
        await using var limiterA = new RedisSqlExecutionConcurrencyLimiter(
            state.Object, new RedisSqlConcurrencyOptions(
                endpointA, key, TimeSpan.FromSeconds(5),
                RateLimiterFailureMode.FailClosed), logger);
        await using var limiterB = new RedisSqlExecutionConcurrencyLimiter(
            state.Object, new RedisSqlConcurrencyOptions(
                endpointB, key, TimeSpan.FromSeconds(5),
                RateLimiterFailureMode.FailClosed), logger);

        await using var leaseA = await limiterA.TryAcquireAsync(ct);
        Assert.NotNull(leaseA);
        // A second client using the same live primary is correctly rejected.
        await using var samePrimary = new RedisSqlExecutionConcurrencyLimiter(
            state.Object, new RedisSqlConcurrencyOptions(
                endpointA, key, TimeSpan.FromSeconds(5),
                RateLimiterFailureMode.FailClosed), logger);
        Assert.Null(await samePrimary.TryAcquireAsync(ct));

        // Distinct, independently healthy primaries both admit: this proves
        // why async Redis failover and split brain cannot be advertised as a
        // strict global SQL admission/lease guarantee.
        await using var leaseB = await limiterB.TryAcquireAsync(ct);
        Assert.NotNull(leaseB);
        Assert.Equal(1L, await witnessA.GetDatabase().SortedSetLengthAsync(key));
        Assert.Equal(1L, await witnessB.GetDatabase().SortedSetLengthAsync(key));
    }

    [Fact]
    public async Task EmbeddedRateLimiter_UsesConfiguredRedisRatherThanHostRedis()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await ConnectionMultiplexer.ConnectAsync(fixture.EndpointA);
        await using var witness = await ConnectionMultiplexer.ConnectAsync(fixture.EndpointB);
        var prefix = "hsql:embedded-rate:" + Guid.NewGuid().ToString("N") + ":";
        var key = prefix + "request:1:60000";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConnectionMultiplexer>(host);
        services.AddHsSqlAgentCore()
            .AddHsSqlAgentRuntime(options =>
            {
                options.SecretProtection = Common.Services.TestSecrets.Create();
                options.RateLimiter.Provider = "Redis";
                options.RateLimiter.ConnectionString = fixture.EndpointB;
                options.RateLimiter.KeyPrefix = prefix;
            });

        await using (var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }))
        {
            Assert.Same(host, provider.GetRequiredService<IConnectionMultiplexer>());
            var limiter = provider.GetRequiredService<IRequestRateLimiter>();
            var request = new RateLimitRequest("request", 1, TimeSpan.FromMinutes(1));
            Assert.True((await limiter.AcquireAsync(request, ct)).IsAllowed);
            Assert.False((await limiter.AcquireAsync(request, ct)).IsAllowed);
            Assert.False(await host.GetDatabase().KeyExistsAsync(key));
            Assert.Equal(2L, (long)await witness.GetDatabase().StringGetAsync(key));
        }

        // The host supplied its own instance; disposing the agent provider must not close it.
        await host.GetDatabase().PingAsync();
    }
}
