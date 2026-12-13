using Common.Models;
using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;
using HsSqlAgent.Server.Models;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HsSqlAgent.Server.Test.Extensions;

public class McpOptionsRegistrationTests
{
    [Theory]
    [InlineData("")]
    [InlineData("/mcp")]
    [InlineData("ftp://sql-agent.example.com/mcp")]
    public void AddHsSqlAgent_ShouldRejectInvalidPublicEndpoint(string endpoint)
    {
        var options = ValidOptions();
        options.Mcp.PublicEndpoint = endpoint;

        var exception = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddHsSqlAgent(options));

        Assert.Contains("Mcp:PublicEndpoint", exception.Message);
    }

    [Theory]
    [InlineData(true, "pOsTgReS", "execute_ddl_sql", true)]
    [InlineData(true, "Postgres", "", false)]
    [InlineData(false, "Postgres", "execute_ddl_sql", false)]
    [InlineData(true, "0", "execute_ddl_sql", false)]
    [InlineData(true, "MySQL", "execute_ddl_sql", false)]
    public async Task DdlDiscovery_RequiresExplicitGrantAndEnabledBoundProvider(
        bool enablePostgres, string provider, string allowedTools, bool expected)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddHsSqlAgentCore(ValidOptions()).AddHsSqlAgentMcp();
        if (enablePostgres)
            services.AddHsSqlAgentPostgresDdl(new PostgresDdlExecutionOptions
            {
                Enabled = true,
                AllowedSchemas = new HashSet<string>(StringComparer.Ordinal) { "app" },
                AllowCreateTable = true
            });

        await using var root = services.BuildServiceProvider();
        await using var scope = root.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Items[McpContextItemKeys.SqlProvider] = provider;
        context.Items[McpContextItemKeys.AllowedTools] = allowedTools;

        var configure = root.GetRequiredService<IOptions<HttpServerTransportOptions>>()
            .Value.ConfigureSessionOptions!;
        var options = new McpServerOptions();
        await configure(context, options, TestContext.Current.CancellationToken);

        Assert.Equal(expected, options.ToolCollection!.Any(tool =>
            tool.ProtocolTool.Name == McpBuiltInTools.ExecuteDdlSql));
    }

    private static HsSqlAgentServiceOptions ValidOptions() => new()
    {
        AdminConnectionString = "Data Source=:memory:",
        SecretProtection = Common.Services.TestSecrets.Create(),
        HmacSecretKey = "test-hmac-key-that-is-at-least-32-bytes",
        JwtSecretKey = "test-jwt-key-that-is-at-least-32-bytes"
    };
}
