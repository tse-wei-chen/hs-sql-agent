using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HsSqlAgent.Server.Test.Extensions;

public sealed class InfrastructureTransportPolicyTests
{
    [Theory]
    [InlineData("Cache")]
    [InlineData("RateLimiter")]
    [InlineData("SecurityPolicySync")]
    [InlineData("OutboundDeliverySync")]
    [InlineData("SqlConcurrency")]
    [InlineData("DmlApprovalStore")]
    public void Runtime_StrictPolicyRejectsPlaintextForEveryRedisConsumer(string capability)
    {
        var services = new ServiceCollection();
        var builder = services.AddHsSqlAgentCore();
        var error = Assert.Throws<InvalidOperationException>(() => builder.AddHsSqlAgentRuntime(options =>
        {
            options.SecretProtection = Common.Services.TestSecrets.Create();
            options.RequireRedisTls = true;
            switch (capability)
            {
                case "Cache": options.Cache.Provider = "Redis"; options.Cache.ConnectionString = "localhost:6379,ssl=false"; break;
                case "RateLimiter": options.RateLimiter.Provider = "Redis"; options.RateLimiter.ConnectionString = "localhost:6379,ssl=false"; break;
                case "SecurityPolicySync": options.SecurityPolicySync.Provider = "Redis"; options.SecurityPolicySync.ConnectionString = "localhost:6379,ssl=false"; break;
                case "OutboundDeliverySync": options.OutboundDeliverySync.Provider = "Redis"; options.OutboundDeliverySync.ConnectionString = "localhost:6379,ssl=false"; break;
                case "SqlConcurrency": options.SqlConcurrency.Provider = "Redis"; options.SqlConcurrency.ConnectionString = "localhost:6379,ssl=false"; break;
                case "DmlApprovalStore": options.DmlApprovalStore.Provider = "Redis"; options.DmlApprovalStore.ConnectionString = "localhost:6379,ssl=false"; break;
            }
        }));
        Assert.Contains(capability, error.Message);
        Assert.Contains("TLS", error.Message);
    }

    [Theory]
    [InlineData("localhost:6380,ssl=true", true, true)]
    [InlineData("localhost:6379,ssl=false", false, true)]
    [InlineData("localhost:6379,ssl=invalid,password=fixture-only", true, false)]
    public void Runtime_ValidatesEffectiveRedisSettingsWithoutConnecting(string connection, bool requireTls, bool valid)
    {
        var builder = new ServiceCollection().AddHsSqlAgentCore();
        void Register() => builder.AddHsSqlAgentRuntime(options =>
        {
            options.SecretProtection = Common.Services.TestSecrets.Create();
            options.RequireRedisTls = requireTls;
            options.Cache.Provider = "Redis";
            options.Cache.ConnectionString = connection;
        });
        if (valid) Register();
        else Assert.DoesNotContain("fixture-only", Assert.Throws<InvalidOperationException>(Register).Message);
    }

    [Theory]
    [InlineData("Postgres", "Host=db.example.test;SSL Mode=VerifyFull", true)]
    [InlineData("Postgres", "Host=db.example.test;SSL Mode=Require", false)]
    [InlineData("Postgres", "Host=/var/run/postgresql;SSL Mode=VerifyFull", false)]
    [InlineData("Sqlite", "Data Source=local.db", true)]
    public void AdminStore_StrictPolicyRequiresVerifiedNetworkTransportButAllowsLocalSqlite(string provider, string connection, bool valid)
    {
        var builder = new ServiceCollection().AddHsSqlAgentCore()
            .AddHsSqlAgentRuntime(options => options.SecretProtection = Common.Services.TestSecrets.Create());
        void Register() => builder.AddHsSqlAgentAdminStore(options =>
        {
            options.Provider = provider;
            options.ConnectionString = connection;
            options.RequireTls = true;
        });
        if (valid) Register();
        else Assert.Contains("TLS", Assert.Throws<InvalidOperationException>(Register).Message);
    }
}
