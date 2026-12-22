using SqlAgent.Service.Factories;
using Admin.Service.Data;
using Admin.Service.Interfaces;
using Admin.Service.Services;
using Admin.Service.Models;
using Common.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Moq;
using SqlAgent.Service.Interfaces;
using HsSqlAgent.Server.Background;
using HsSqlAgent.Server.Middleware;
using Xunit;

namespace HsSqlAgent.Server.Test.Middleware;

public class McpAccessKeyAuthMiddlewareTests
{
    private readonly Mock<IMcpAccessKeyService> _keyServiceMock;
    private readonly Mock<IAuditService> _auditServiceMock;
    private readonly Mock<IMcpAccessKeyLastUsedQueue> _lastUsedQueueMock;
    private readonly Mock<IDbSetterService> _dbSetterServiceMock;
    private readonly Mock<ICryptoService> _cryptoServiceMock;
    private readonly Mock<ILogger<McpAccessKeyAuthMiddleware>> _loggerMock;
    private readonly McpAccessKeyAuthMiddleware _middleware;

    public McpAccessKeyAuthMiddlewareTests()
    {
        _keyServiceMock = new Mock<IMcpAccessKeyService>();
        _auditServiceMock = new Mock<IAuditService>();
        _lastUsedQueueMock = new Mock<IMcpAccessKeyLastUsedQueue>();
        _dbSetterServiceMock = new Mock<IDbSetterService>();
        _cryptoServiceMock = new Mock<ICryptoService>();
        _cryptoServiceMock
            .Setup(c => c.DecryptText("encrypted-password", It.IsAny<string>()))
            .Returns("decrypted");
        _loggerMock = new Mock<ILogger<McpAccessKeyAuthMiddleware>>();

        _middleware = new McpAccessKeyAuthMiddleware(
            _keyServiceMock.Object,
            _auditServiceMock.Object,
            _lastUsedQueueMock.Object,
            _dbSetterServiceMock.Object,
            _cryptoServiceMock.Object,
            _loggerMock.Object
        );
    }

    [Fact]
    public async Task InvokeAsync_ShouldReturn401_WhenMissingKey()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Response.Body = new MemoryStream();

        RequestDelegate next = _ => Task.CompletedTask;

        await _middleware.InvokeAsync(context, next);

        Assert.Equal(401, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_ShouldProtectConfiguredNonDefaultMcpPath()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/gateway/mcp";
        context.Response.Body = new MemoryStream();
        var nextCalled = false;

        await _middleware.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.False(nextCalled);
    }

    [Fact]
    public async Task InvokeAsync_ShouldReturn401_WhenInvalidKey()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.Headers.Authorization = "Bearer invalid-key-format";
        context.Response.Body = new MemoryStream();

        _keyServiceMock.Setup(k => k.ValidateAsync("invalid-key-format", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpAccessKeyValidationResult { IsValid = false, Reason = "Key not found." });

        RequestDelegate next = _ => Task.CompletedTask;

        await _middleware.InvokeAsync(context, next);

        Assert.Equal(401, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_ShouldCallNext_WhenValidKey()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.Headers.Authorization = "Bearer valid-prefix-validkey123";
        context.Response.Body = new MemoryStream();

        var validationResult = new McpAccessKeyValidationResult
        {
            IsValid = true,
            KeyId = 1,
            Name = "Test Key",
            DbManagementId = 10,
            DatabaseConfiguration = new McpRuntimeDatabaseConfiguration
            {
                SqlProvider = "PostgreSQL",
                Host = "localhost",
                Port = "5432",
                Database = "testdb",
                Username = "admin",
                PasswordHash = "encrypted-password"
            },
            AllowedTools = "execute_query_sql,get_tables",
            CorsAllowedOrigins = "http://localhost:3000",
            TableWhitelist = "dbo.users,dbo.orders"
        };

        _keyServiceMock.Setup(k => k.ValidateAsync("valid-prefix-validkey123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(validationResult);

        _lastUsedQueueMock.Setup(q => q.TryEnqueue(1)).Returns(true);

        _dbSetterServiceMock.Setup(d => d.BuildDbConnectionAsync(
                It.Is<BuildDbConnectionModel>(model =>
                    model.Provider == "PostgreSQL" &&
                    model.Host == "localhost" &&
                    model.Port == "5432" &&
                    model.Database == "testdb" &&
                    model.Username == "admin" &&
                    model.Password == "decrypted"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("Host=localhost;Port=5432;Database=testdb;Username=admin;Password=decrypted");

        var nextCalled = false;
        RequestDelegate next = ctx =>
        {
            nextCalled = true;
            Assert.Equal("PostgreSQL", ctx.Items[Common.Models.McpContextItemKeys.SqlProvider]);
            Assert.Equal("Host=localhost;Port=5432;Database=testdb;Username=admin;Password=decrypted", ctx.Items[Common.Models.McpContextItemKeys.SqlConnectionString]);
            Assert.Equal(1, ctx.Items[Common.Models.McpContextItemKeys.AccessKeyId]);
            Assert.Equal(10, ctx.Items[Common.Models.McpContextItemKeys.DbManagementId]);
            Assert.Equal("execute_query_sql,get_tables", ctx.Items[Common.Models.McpContextItemKeys.AllowedTools]);
            Assert.Equal("dbo.users,dbo.orders", ctx.Items[Common.Models.McpContextItemKeys.TableWhitelist]);
            return Task.CompletedTask;
        };

        await _middleware.InvokeAsync(context, next);

        Assert.True(nextCalled);
    }

    [Fact]
    public async Task InvokeAsync_ShouldUseXMcpServerKeyHeader_WhenAuthorizationIsMissing()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.Headers["X-MCP-Server-Key"] = "header-key-value";
        context.Response.Body = new MemoryStream();

        _keyServiceMock.Setup(k => k.ValidateAsync("header-key-value", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpAccessKeyValidationResult { IsValid = true, KeyId = 2, Name = "Header Key" });

        _lastUsedQueueMock.Setup(q => q.TryEnqueue(2)).Returns(true);

        var nextCalled = false;
        RequestDelegate next = _ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        };

        await _middleware.InvokeAsync(context, next);
        Assert.True(nextCalled);
    }

    [Fact]
    public async Task InvokeAsync_ShouldReturn403_WhenCorsOriginNotAllowed()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/mcp";
        context.Request.Headers.Authorization = "Bearer test-key";
        context.Request.Headers.Origin = "http://evil-site.com";
        context.Response.Body = new MemoryStream();

        _keyServiceMock.Setup(k => k.ValidateAsync("test-key", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpAccessKeyValidationResult
            {
                IsValid = true,
                KeyId = 1,
                Name = "Restricted Key",
                CorsAllowedOrigins = "http://localhost:3000",
                CorsAllowedOriginsSet = new HashSet<string> { "http://localhost:3000" }
            });

        _lastUsedQueueMock.Setup(q => q.TryEnqueue(1)).Returns(true);

        RequestDelegate next = _ => Task.CompletedTask;

        await _middleware.InvokeAsync(context, next);

        Assert.Equal(403, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_RejectsExpiredAuthoritativeIdentity()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer expired-key";
        context.Response.Body = new MemoryStream();
        _keyServiceMock.Setup(k => k.ValidateAsync("expired-key", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpAccessKeyValidationResult
            {
                IsValid = true, KeyId = 1, ExpiresAt = DateTime.UtcNow.AddSeconds(-1)
            });
        var admitted = false;
        await _middleware.InvokeAsync(context, _ => { admitted = true; return Task.CompletedTask; });
        Assert.False(admitted);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_RevalidatesGrantOnEveryRequest()
    {
        _keyServiceMock.SetupSequence(k => k.ValidateAsync("key", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpAccessKeyValidationResult { IsValid = true, KeyId = 42, AllowedTools = "get_tables,execute_dml_sql" })
            .ReturnsAsync(new McpAccessKeyValidationResult { IsValid = true, KeyId = 42, AllowedTools = "get_tables" });
        foreach (var expected in new[] { "get_tables,execute_dml_sql", "get_tables" })
        {
            var context = new DefaultHttpContext();
            context.Request.Headers.Authorization = "Bearer key";
            context.Response.Body = new MemoryStream();
            await _middleware.InvokeAsync(context, _ => Task.CompletedTask);
            Assert.Equal(expected, context.Items[Common.Models.McpContextItemKeys.AllowedTools]);
        }
        _keyServiceMock.Verify(k => k.ValidateAsync("key", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_PreviousPositiveAdmissionCannotAuthorizeRevokedKey(bool publishedConstructor)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer revoked-key";
        context.Response.Body = new MemoryStream();
        var middleware = publishedConstructor
            ? new McpAccessKeyAuthMiddleware(_keyServiceMock.Object, _auditServiceMock.Object,
                _lastUsedQueueMock.Object, new Mock<ICacheService>(MockBehavior.Strict).Object,
                _dbSetterServiceMock.Object, _cryptoServiceMock.Object,
                Options.Create(new McpKeySettings { HmacSecretKey = new string('s', 32) }),
                _loggerMock.Object)
            : _middleware;
        _keyServiceMock.SetupSequence(k => k.ValidateAsync("revoked-key", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new McpAccessKeyValidationResult { IsValid = true, KeyId = 42 })
            .ReturnsAsync(new McpAccessKeyValidationResult { IsValid = false, Reason = "Key revoked." });
        var prior = new DefaultHttpContext();
        prior.Request.Headers.Authorization = "Bearer revoked-key";
        prior.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(prior, _ => Task.CompletedTask);
        Assert.Equal(StatusCodes.Status200OK, prior.Response.StatusCode);
        var admitted = false;
        await middleware.InvokeAsync(context, _ => { admitted = true; return Task.CompletedTask; });
        Assert.False(admitted);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }


    [Fact]
    public async Task InvokeAsync_CommittedRevocationDeniesNextAdmissionAgainstRealStore()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options;
        await using var writer = new AdminContext(options);
        await writer.Database.EnsureCreatedAsync(ct);
        var signing = Options.Create(new McpKeySettings { HmacSecretKey = new string('s', 32) });
        var cache = new Mock<ICacheService>();
        var policy = new Mock<ISecurityPolicyRuntimeState>();
        McpAccessKeyService Service(AdminContext db) => new(db, signing, _cryptoServiceMock.Object,
            cache.Object, policy.Object);
        var issuer = Service(writer);
        var issued = await issuer.IssueKeyAsync(new IssueMcpAccessKeyModel { Name = "admission" }, "setup", ct);
        await using var reader = new AdminContext(options);
        var middleware = new McpAccessKeyAuthMiddleware(Service(reader), _auditServiceMock.Object,
            _lastUsedQueueMock.Object, _dbSetterServiceMock.Object, _cryptoServiceMock.Object, _loggerMock.Object);

        async Task<(int Status, bool Admitted)> AdmitAsync()
        {
            var context = new DefaultHttpContext();
            context.Request.Headers.Authorization = "Bearer " + issued.PlaintextKey;
            context.Response.Body = new MemoryStream();
            context.RequestAborted = ct;
            var admitted = false;
            await middleware.InvokeAsync(context, _ => { admitted = true; return Task.CompletedTask; });
            return (context.Response.StatusCode, admitted);
        }

        Assert.Equal((StatusCodes.Status200OK, true), await AdmitAsync());
        Assert.True(await issuer.RevokeKeyAsync(issued.Id, "admin", ct));
        Assert.Equal((StatusCodes.Status401Unauthorized, false), await AdmitAsync());
    }

}
