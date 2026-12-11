using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using HsSqlAgent.Server.Authorization;
using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace HsSqlAgent.Server.Test.Extensions;

public sealed class MountedHostContractTests
{
    private const string Key = "mount-test-query-only-key";
    private const string Policy = "Host.SqlAgentAdmin";

    [Fact]
    public async Task MountedHost_KeepsHostRoutesAndCanonicalAuthorizationAndAuthenticatesMcp()
    {
        var directory = Directory.CreateTempSubdirectory("hsagent-mount-");
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddAuthentication("Probe")
                .AddScheme<AuthenticationSchemeOptions, ProbeAuthentication>("Probe", _ => { });
            builder.Services.AddAuthorization(options => options.AddPolicy(Policy, policy =>
                policy.RequireAuthenticatedUser().RequireAssertion(context =>
                    context.Resource is HsSqlAgentPermissionResource resource &&
                    resource.Permissions.Contains("/runtime/mcp-keys.view", StringComparer.Ordinal) &&
                    context.User.HasClaim("mount-access", "yes"))));

            var options = Options(Path.Combine(directory.FullName, "admin.db"));
            options.Mcp.PublicEndpoint = "https://example.test/sql-agent/mcp";
            options.Bootstrap.Databases.Add(new BootstrapDatabaseOptions
            {
                BootstrapId = "mount-target",
                Provider = "Sqlite",
                Database = Path.Combine(directory.FullName, "target.db"),
                McpKeys = [new() { BootstrapId = "mount-key", Key = Key, AllowedTools = "execute_query_sql" }]
            });
            builder.Services.AddHsSqlAgentCore(options).WithMountPath("/sql-agent").WithLoopbackHttp()
                .AddHsSqlAgentHostAuthorization(Policy)
                .AddHsSqlAgentAdminApi()
                .AddHsSqlAgentMcp();

            await using var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseHsSqlAgentAdminApi();
            app.UseHsSqlAgentMcp();
            app.MapControllers();
            app.MapGet("/api/runtime/client-config", () => "host-api");
            app.MapGet("/mcp", () => "host-mcp");
            Assert.Throws<InvalidOperationException>(() => app.UseHsSqlAgentAdminUi());

            await app.StartAsync(ct);
            var server = app.Services.GetRequiredService<IServer>();
            var address = server.Features.Get<IServerAddressesFeature>()!.Addresses.Single(value =>
                value.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) && !value.EndsWith(":0", StringComparison.Ordinal));
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            Assert.Equal("host-api", await http.GetStringAsync("/api/runtime/client-config", ct));
            Assert.Equal("host-mcp", await http.GetStringAsync("/mcp", ct));
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/sql-agent-extra/api/runtime/client-config", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/runtime/mcp-keys", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/sql-agent/api/auth/first-run", ct)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/sql-agent/api/runtime/client-config", ct)).StatusCode);

            http.DefaultRequestHeaders.Add("X-Test-Host-Identity", "denied");
            Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/sql-agent/api/runtime/client-config", ct)).StatusCode);
            http.DefaultRequestHeaders.Remove("X-Test-Host-Identity");
            http.DefaultRequestHeaders.Add("X-Test-Host-Identity", "allowed");
            using var config = JsonDocument.Parse(await http.GetStringAsync("/sql-agent/api/runtime/client-config", ct));
            Assert.Equal(options.Mcp.PublicEndpoint, config.RootElement.GetProperty("mcpEndpoint").GetString());

            // Host authentication must not replace MCP key authentication.
            using var denied = await SendInitialize(http, null, ct);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            http.DefaultRequestHeaders.Remove("X-Test-Host-Identity");
            using var accepted = await SendInitialize(http, Key, ct);
            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            Assert.True(accepted.Headers.Contains("Mcp-Session-Id"));
            accepted.Dispose();
            denied.Dispose();
            await app.StopAsync(ct);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void MountPath_RejectsAmbiguousOrReservedPaths()
    {
        foreach (var path in new[] { "sql-agent", "/sql-agent/", "/sql//agent", "/sql/../agent", "/sql%2fagent", "/sql?x=1", "/sql/{id}" })
        {
            var registration = new ServiceCollection().AddHsSqlAgentCore();
            Assert.Throws<ArgumentException>(() => registration.WithMountPath(path));
        }
    }

    [Fact]
    public void MountPath_RejectsLateConfigurationAndIncompleteOidc()
    {
        var registered = new ServiceCollection().AddHsSqlAgentCore(Options(":memory:")).AddHsSqlAgentAdminApi();
        Assert.Throws<InvalidOperationException>(() => registered.WithMountPath("/sql-agent"));
        var mounted = new ServiceCollection().AddHsSqlAgentCore(Options(":memory:")).WithMountPath("/sql-agent");
        Assert.Throws<InvalidOperationException>(() => mounted.WithMountPath("/other"));
        Assert.Throws<InvalidOperationException>(() => mounted.AddHsSqlAgentBuiltInAuth(options => options.EnterpriseIdentity.OidcEnabled = true));
    }

    private static HsSqlAgentServiceOptions Options(string database) => new()
    {
        AdminConnectionString = $"Data Source={database};Pooling=False",
        SecretProtection = Common.Services.TestSecrets.Create(),
        HmacSecretKey = new string('H', 64),
        JwtSecretKey = new string('J', 64)
    };

    private static async Task<HttpResponseMessage> SendInitialize(HttpClient http, string? key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/sql-agent/mcp")
        {
            Content = JsonContent.Create(new
            {
                jsonrpc = "2.0", id = 1, method = "initialize",
                @params = new { protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "mount-test", version = "1" } }
            })
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (key is not null) request.Headers.Add("X-MCP-Server-Key", key);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private sealed class ProbeAuthentication(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var identity = Request.Headers["X-Test-Host-Identity"].ToString();
            if (identity.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
            var principal = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "host-user"), new Claim("mount-access", identity == "allowed" ? "yes" : "no")], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }
}
