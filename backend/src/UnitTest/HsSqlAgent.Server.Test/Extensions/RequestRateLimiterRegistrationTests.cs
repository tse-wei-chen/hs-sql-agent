using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using HsSqlAgent.Server.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using StackExchange.Redis;
using Xunit;

namespace HsSqlAgent.Server.Test.Extensions;

public class RequestRateLimiterRegistrationTests
{
    [Fact]
    public void AddHsSqlAgent_ShouldRegisterMemoryProviderByDefault()
    {
        var services = new ServiceCollection();

        services.AddHsSqlAgent(CreateOptions());

        var registration = Assert.Single(
            services,
            x => x.ServiceType == typeof(IRequestRateLimiter));
        Assert.Equal(typeof(MemoryRequestRateLimiter), registration.ImplementationType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AddHsSqlAgent_RedisRateLimiterPreservesHostConnection(bool hostFirst)
    {
        var services = new ServiceCollection();
        var hostConnection = Mock.Of<IConnectionMultiplexer>();
        var options = CreateOptions();
        options.RateLimiterProvider = "Redis";
        options.RateLimiterConnectionString = "localhost:6379";

        if (hostFirst) services.AddSingleton(hostConnection);
        services.AddHsSqlAgent(options);
        if (!hostFirst) services.AddSingleton(hostConnection);

        using var provider = services.BuildServiceProvider();
        Assert.Same(hostConnection, provider.GetRequiredService<IConnectionMultiplexer>());
        Assert.Same(hostConnection, Assert.Single(provider.GetServices<IConnectionMultiplexer>()));
    }

    [Fact]
    public void AddHsSqlAgent_ShouldRejectRedisWithoutConnectionString()
    {
        var options = CreateOptions();
        options.RateLimiterProvider = "Redis";

        var exception = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddHsSqlAgent(options));

        Assert.Contains("connection string is required", exception.Message);
    }

    private static HsSqlAgentServiceOptions CreateOptions() => new()
    {
        AdminConnectionString = "Data Source=:memory:",
        SecretProtection = Common.Services.TestSecrets.Create(),
        HmacSecretKey = "test-hmac-key-that-is-at-least-32-bytes",
        JwtSecretKey = "test-jwt-key-that-is-at-least-32-bytes"
    };
}
