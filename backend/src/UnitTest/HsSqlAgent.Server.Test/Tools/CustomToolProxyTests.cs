using SqlAgent.Service.Core.Execution;
using System.Data.Common;
using System.Text.Json;
using Admin.Service.Data.Entites;
using Admin.Service.Interfaces;
using Admin.Service.Models;
using HsSqlAgent.Server.Services;
using HsSqlCore.Compiler;
using HsSqlAgent.Server.Tools;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using Moq;
using SqlAgent.Service.Interfaces;
using Xunit;

namespace HsSqlAgent.Server.Test.Tools;

public class CustomToolProxyTests
{
    private readonly Mock<ICustomSqlToolService> _toolServiceMock;
    private readonly Mock<IHttpContextAccessor> _httpContextAccessorMock;
    private readonly Mock<ISqlProviderFactory> _providerFactoryMock;
    private readonly Mock<IAuditService> _auditServiceMock;
    private readonly Mock<IQueryValueParserService> _queryValueParserMock;
    private readonly Mock<ISecurityPolicyRuntimeState> _securityPolicyRuntimeStateMock;
    private readonly Mock<ISqlExecutionConcurrencyLimiter> _sqlConcurrencyLimiterMock;
    private readonly Mock<ITypedQueryRuntime> _typedQueryRuntimeMock;
    private readonly CustomToolProxy _proxy;

    public CustomToolProxyTests()
    {
        _toolServiceMock = new Mock<ICustomSqlToolService>();
        _httpContextAccessorMock = new Mock<IHttpContextAccessor>();
        _providerFactoryMock = new Mock<ISqlProviderFactory>();
        _auditServiceMock = new Mock<IAuditService>();
        _queryValueParserMock = new Mock<IQueryValueParserService>();
        _securityPolicyRuntimeStateMock = new Mock<ISecurityPolicyRuntimeState>();
        _sqlConcurrencyLimiterMock = new Mock<ISqlExecutionConcurrencyLimiter>();
        _typedQueryRuntimeMock = new Mock<ITypedQueryRuntime>();
        _typedQueryRuntimeMock.As<ITypedQueryRuntimeFacts>();
        _sqlConcurrencyLimiterMock
            .Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IAsyncDisposable>());
        _securityPolicyRuntimeStateMock.Setup(s => s.GetCurrent()).Returns(new SecurityPolicyModel
        {
            QueryMaxRows = 1000,
            QueryTimeoutSeconds = 30,
            RequireWhereForUpdate = false,
            RequireWhereForDelete = false,
            AllowFullTableUpdate = true,
            AllowFullTableDelete = true,
            DmlMaxAffectedRows = 100
        });

        var context = new DefaultHttpContext();
        context.Items[Common.Models.McpContextItemKeys.SqlProvider] = "Postgres";
        context.Items[Common.Models.McpContextItemKeys.SqlConnectionString] = "Host=localhost;Database=testdb";
        context.Items[Common.Models.McpContextItemKeys.AccessKeyId] = 7;
        context.Items[Common.Models.McpContextItemKeys.DbManagementId] = 42;
        context.Items[Common.Models.McpContextItemKeys.DatabaseName] = "testdb";
        context.Items[Common.Models.McpContextItemKeys.AllowedTools] = string.Empty;
        context.Items[Common.Models.McpContextItemKeys.TableWhitelist] = string.Empty;
        _httpContextAccessorMock.Setup(h => h.HttpContext).Returns(context);

        _proxy = new CustomToolProxy(
            "test_tool",
            _toolServiceMock.Object,
            _httpContextAccessorMock.Object,
            _providerFactoryMock.Object,
            _auditServiceMock.Object,
            _queryValueParserMock.Object,
            _securityPolicyRuntimeStateMock.Object,
            _sqlConcurrencyLimiterMock.Object,
            _typedQueryRuntimeMock.Object);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_QueryTool_UntrustedProviderException_IsRedactedAtMcpBoundary(bool auditUnavailable)
    {
        const string secret = "Password=super-secret; SQL=SELECT * FROM internal.payments";
        _toolServiceMock.Setup(x => x.GetPublishedToolByNameAsync(
                "test_tool", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomSqlTool
            {
                Name = "test_tool",
                Type = "Query",
                SqlTemplate = "SELECT id FROM public.users"
            });
        SetupPostgresProvider();
        if (auditUnavailable)
            _auditServiceMock.Setup(x => x.WriteEventAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<AuditEventContext>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("Audit persistence failure: " + secret));
        _typedQueryRuntimeMock.As<ITypedQueryRuntimeFacts>()
            .Setup(x => x.ExecuteWithFactsAsync(
                It.IsAny<ISqlProvider>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<SqlAgentToolType>(), It.IsAny<SecurityPolicyModel>(),
                It.IsAny<IReadOnlySet<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException(secret));

        var result = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("execution.failed", result, StringComparison.Ordinal);
        Assert.DoesNotContain("super-secret", result);
        Assert.DoesNotContain("payments", result);
        Assert.DoesNotContain("execute_dml_sql", result, StringComparison.OrdinalIgnoreCase);
        _auditServiceMock.Verify(x => x.WriteEventAsync(
            "mcp.test_tool.executed", "test_tool", "failed",
            It.IsAny<AuditEventContext>(), "Query execution failed. Check server diagnostics.", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaturatedCustomDmlPreflight_CannotOpenUnbudgetedProviderConnection(bool auditUnavailable)
    {
        _toolServiceMock.Setup(x => x.GetPublishedToolByNameAsync(
                "test_tool", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomSqlTool
            {
                Name = "test_tool",
                Type = "DML",
                SqlTemplate = "INSERT INTO public.users (id) VALUES (7)"
            });
        var physicalConnections = new Mock<IDbConnectionFactory>(MockBehavior.Strict);
        var provider = new Mock<ISqlProvider>();
        provider.SetupGet(x => x.Type).Returns(SqlAgentToolType.Postgres);
        provider.SetupGet(x => x.Connections).Returns(physicalConnections.Object);
        _providerFactoryMock.Setup(x => x.GetProvider(SqlAgentToolType.Postgres))
            .Returns(provider.Object);
        _sqlConcurrencyLimiterMock.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IAsyncDisposable?)null);
        if (auditUnavailable)
            _auditServiceMock.Setup(x => x.WriteEventAsync(
                    It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<AuditEventContext>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new IOException("Audit failure: Password=super-secret"));

        var result = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("server.busy", result, StringComparison.Ordinal);
        physicalConnections.VerifyNoOtherCalls();
        _sqlConcurrencyLimiterMock.Verify(
            x => x.TryAcquireAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Execute_ShouldReturnError_WhenToolNotFound()
    {
        _toolServiceMock.Setup(t => t.GetPublishedToolByNameAsync("test_tool", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync((CustomSqlTool?)null);

        var result = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("not available", result);
    }

    [Fact]
    public async Task Execute_MissingToolAuthorizationContext_FailsClosed()
    {
        _httpContextAccessorMock.Object.HttpContext!.Items.Remove(Common.Models.McpContextItemKeys.AllowedTools);

        var result = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("tool authorization context is missing", result, StringComparison.OrdinalIgnoreCase);
        _toolServiceMock.Verify(
            x => x.GetPublishedToolByNameAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Execute_ShouldRecheckAllowedTools_ForExistingSession()
    {
        _httpContextAccessorMock.Object.HttpContext!.Items[Common.Models.McpContextItemKeys.AllowedTools] = "get_tables";

        var result = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("does not have permission", result);
        _toolServiceMock.Verify(
            x => x.GetPublishedToolByNameAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Execute_QueryTool_UsesParserNativeTypedRuntime()
    {
        var tool = new CustomSqlTool
        {
            Name = "test_tool",
            Type = "Query",
            SqlTemplate = "SELECT email FROM users WHERE email = {{email}}",
            ParametersJson = """[{"name":"email","type":"string"}]"""
        };
        _toolServiceMock.Setup(t => t.GetPublishedToolByNameAsync("test_tool", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tool);
        _queryValueParserMock.Setup(q => q.UnwrapJsonElement(It.IsAny<JsonElement>()))
            .Returns("email");

        SetupPostgresProvider();
        _typedQueryRuntimeMock.As<ITypedQueryRuntimeFacts>().Setup(r => r.ExecuteWithFactsAsync(
                It.Is<ISqlProvider>(provider => provider.Type == SqlAgentToolType.Postgres),
                "Host=localhost;Database=testdb",
                It.Is<string>(sql => sql.Contains("users", StringComparison.OrdinalIgnoreCase)),
                SqlAgentToolType.Postgres,
                It.Is<SecurityPolicyModel>(p => p.QueryMaxRows == 1000 && p.QueryTimeoutSeconds == 30),
                It.IsAny<IReadOnlySet<string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueryExecutionWithFacts(
                new QueryExecutionResult(
                    [new Dictionary<string, object?> { ["email"] = "test@example.com" }],
                    1,
                    TimeSpan.Zero,
                    []),
                SqlCoreInspection.GetQueryFacts("SELECT email FROM users", SqlAgentToolType.Postgres)));

        var result = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { email = "test@example.com" }),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("test@example.com", result);
        _typedQueryRuntimeMock.VerifyAll();
    }

    [Fact]
    public async Task Execute_QueryTool_MissingTableAuthorizationContext_FailsClosed()
    {
        var tool = new CustomSqlTool
        {
            Name = "test_tool",
            Type = "Query",
            SqlTemplate = "SELECT * FROM users"
        };
        _toolServiceMock.Setup(t => t.GetPublishedToolByNameAsync("test_tool", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tool);
        SetupPostgresProvider();
        _httpContextAccessorMock.Object.HttpContext!.Items.Remove(Common.Models.McpContextItemKeys.TableWhitelist);

        var result = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("table authorization context is missing", result, StringComparison.OrdinalIgnoreCase);
        _typedQueryRuntimeMock.As<ITypedQueryRuntimeFacts>().Verify(x => x.ExecuteWithFactsAsync(
            It.IsAny<ISqlProvider>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<SqlAgentToolType>(),
            It.IsAny<SecurityPolicyModel>(),
            It.IsAny<IReadOnlySet<string>?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Execute_ShouldReturnError_WhenSqlConfigMissing()
    {
        var emptyContext = new DefaultHttpContext();
        emptyContext.Items[Common.Models.McpContextItemKeys.DbManagementId] = 42;
        emptyContext.Items[Common.Models.McpContextItemKeys.AllowedTools] = string.Empty;
        emptyContext.Items[Common.Models.McpContextItemKeys.TableWhitelist] = string.Empty;
        _httpContextAccessorMock.Setup(h => h.HttpContext).Returns(emptyContext);

        var tool = new CustomSqlTool
        {
            Name = "test_tool",
            Type = "Query",
            SqlTemplate = "SELECT * FROM users"
        };
        _toolServiceMock.Setup(t => t.GetPublishedToolByNameAsync("test_tool", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tool);

        var result = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("missing", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Execute_ShouldRequireElicitationForDmlTool()
    {
        var tool = new CustomSqlTool
        {
            Name = "delete_user",
            Type = "DML",
            SqlTemplate = "DELETE FROM users"
        };
        _toolServiceMock.Setup(t => t.GetPublishedToolByNameAsync("delete_user", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tool);
        SetupPostgresProvider();

        var dmlProxy = new CustomToolProxy(
            "delete_user",
            _toolServiceMock.Object,
            _httpContextAccessorMock.Object,
            _providerFactoryMock.Object,
            _auditServiceMock.Object,
            _queryValueParserMock.Object,
            _securityPolicyRuntimeStateMock.Object,
            _sqlConcurrencyLimiterMock.Object);

        var result = await dmlProxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            server: null,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("does not support", result, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_InsertValuesDml_DeclinedApprovalPreservesAuditDefinition(bool builtIn)
    {
        var tool = new CustomSqlTool
        {
            Name = "insert_user",
            Type = "DML",
            SqlTemplate = "INSERT INTO public.users (id, name) VALUES (1, 'Alice')"
        };
        _toolServiceMock.Setup(t => t.GetPublishedToolByNameAsync("insert_user", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tool);

        var metadata = new Mock<IProviderMetadataReader>(MockBehavior.Strict);
        var verificationConnection = new Mock<DbConnection>();
        verificationConnection.SetupGet(x => x.State).Returns(System.Data.ConnectionState.Open);
        verificationConnection.SetupGet(x => x.ServerVersion).Returns("17.5");
        verificationConnection.Setup(x => x.OpenAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var connections = new Mock<IDbConnectionFactory>(MockBehavior.Strict);
        connections.Setup(x => x.Create("Host=localhost;Database=testdb"))
            .Returns(verificationConnection.Object);
        var provider = new Mock<ISqlProvider>();
        provider.SetupGet(x => x.Type).Returns(SqlAgentToolType.Postgres);
        provider.SetupGet(x => x.Metadata).Returns(metadata.Object);
        provider.SetupGet(x => x.Connections).Returns(connections.Object);
        _providerFactoryMock.Setup(f => f.GetProvider(SqlAgentToolType.Postgres)).Returns(provider.Object);

        var approval = new DecliningApprovalClient();

        if (builtIn)
        {
            _httpContextAccessorMock.Object.HttpContext!.Items[Common.Models.McpContextItemKeys.AllowedTools] =
                "execute_dml_sql";
            var builtInTool = new SqlAgentTool(
                _httpContextAccessorMock.Object,
                _providerFactoryMock.Object,
                _auditServiceMock.Object,
                Mock.Of<IDbSemanticService>(),
                _securityPolicyRuntimeStateMock.Object,
                _sqlConcurrencyLimiterMock.Object,
                dmlApprovalProvider: new ElicitationDmlApprovalProvider(approval));

            var result = await builtInTool.ExecuteDmlSql(
                tool.SqlTemplate, null!, TestContext.Current.CancellationToken);

            Assert.False(result.Committed);
            Assert.Equal("rejected", result.ApprovalDecision);
            Assert.Contains("cancelled by user", result.Message, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            var dmlProxy = new CustomToolProxy(
                "insert_user",
                _toolServiceMock.Object,
                _httpContextAccessorMock.Object,
                _providerFactoryMock.Object,
                _auditServiceMock.Object,
                _queryValueParserMock.Object,
                _securityPolicyRuntimeStateMock.Object,
                _sqlConcurrencyLimiterMock.Object);

            var result = await dmlProxy.Execute(
                JsonSerializer.SerializeToElement(new { }),
                approval,
                TestContext.Current.CancellationToken);

            Assert.Contains("cancelled by user", result, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(1, approval.ElicitCount);
        connections.Verify(x => x.Create("Host=localhost;Database=testdb"), Times.Exactly(2));
        metadata.VerifyNoOtherCalls();

        var expectedEvent = builtIn ? "mcp.dml.executed" : "mcp.insert_user.executed";
        var expectedTarget = builtIn ? "public.users" : "insert_user";
        var expectedOperation = builtIn ? "INSERT" : "insert";
        _auditServiceMock.Verify(x => x.WriteEventAsync(
            expectedEvent, expectedTarget, "cancelled",
            It.Is<AuditEventContext>(audit => audit.Operation == "insert"
                && audit.ApprovalStatus == "declined"
                && audit.Definition != null
                && audit.Definition.Contains("\"StatementCount\":1")
                && (builtIn != audit.Definition.Contains("\"ApprovalRequestId\":"))
                && audit.Definition.Contains("\"Index\":1")
                && audit.Definition.Contains("\"Operation\":\"" + expectedOperation + "\"")
                && audit.Definition.Contains("\"TableName\":\"public.users\"")
                && audit.Definition.Contains("\"ValueFields\":[\"id\",\"name\"]")
                && audit.Definition.Contains("\"HasWhere\":false")
                && !audit.Definition.Contains("Alice")),
            It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Execute_InsertSelectCustomTool_RemainsFailClosed()
    {
        var tool = new CustomSqlTool
        {
            Name = "insert_user",
            Type = "DML",
            SqlTemplate = "INSERT INTO public.users (name) SELECT name FROM public.pending_users"
        };
        _toolServiceMock.Setup(t => t.GetPublishedToolByNameAsync("insert_user", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tool);
        SetupPostgresProvider();

        var dmlProxy = new CustomToolProxy(
            "insert_user",
            _toolServiceMock.Object,
            _httpContextAccessorMock.Object,
            _providerFactoryMock.Object,
            _auditServiceMock.Object,
            _queryValueParserMock.Object,
            _securityPolicyRuntimeStateMock.Object,
            _sqlConcurrencyLimiterMock.Object);

        var result = await dmlProxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            approvalClient: null,
            TestContext.Current.CancellationToken);

        Assert.Contains("INSERT ... SELECT", result, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fail-closed", result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Execute_ShouldLogTypedQueryRowCountOnSuccess()
    {
        var tool = new CustomSqlTool
        {
            Name = "test_tool",
            Type = "Query",
            SqlTemplate = "SELECT * FROM users"
        };
        _toolServiceMock.Setup(t => t.GetPublishedToolByNameAsync("test_tool", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tool);

        SetupPostgresProvider();
        _typedQueryRuntimeMock.As<ITypedQueryRuntimeFacts>().Setup(r => r.ExecuteWithFactsAsync(
                It.Is<ISqlProvider>(provider => provider.Type == SqlAgentToolType.Postgres),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<SqlAgentToolType>(),
                It.IsAny<SecurityPolicyModel>(),
                It.IsAny<IReadOnlySet<string>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueryExecutionWithFacts(
                new QueryExecutionResult([], 0, TimeSpan.Zero, []),
                SqlCoreInspection.GetQueryFacts("SELECT * FROM users", SqlAgentToolType.Postgres)));

        _ = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            cancellationToken: TestContext.Current.CancellationToken);

        _auditServiceMock.Verify(a => a.WriteEventAsync(
            "mcp.test_tool.executed",
            "test_tool",
            "success",
            It.Is<AuditEventContext>(c =>
                c.ToolName == "test_tool"
                && c.Operation == "select"
                && c.ReturnedRows == 0
                && c.Definition != null
                && !c.Definition.Contains("test@example.com")),
            It.Is<string>(s => s.Contains("Query")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Execute_ShouldLogAuditOnFailure()
    {
        _toolServiceMock.Setup(t => t.GetPublishedToolByNameAsync("test_tool", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync((CustomSqlTool?)null);

        _ = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            cancellationToken: TestContext.Current.CancellationToken);

        _auditServiceMock.Verify(a => a.WriteLogAsync(
            "mcp.test_tool.executed",
            "test_tool",
            "failed",
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Execute_QueryTool_RevokedLease_DiscardsLateProviderSuccess()
    {
        using var lostLease = new CancellationTokenSource();
        _toolServiceMock.Setup(x => x.GetPublishedToolByNameAsync(
                "test_tool", 42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CustomSqlTool
            {
                Name = "test_tool",
                Type = "Query",
                SqlTemplate = "SELECT id FROM public.users"
            });
        SetupPostgresProvider();
        _sqlConcurrencyLimiterMock
            .Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RevocableTestLease(lostLease.Token));

        _typedQueryRuntimeMock.As<ITypedQueryRuntimeFacts>()
            .Setup(x => x.ExecuteWithFactsAsync(
                It.IsAny<ISqlProvider>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<SqlAgentToolType>(), It.IsAny<SecurityPolicyModel>(),
                It.IsAny<IReadOnlySet<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                // A provider may ignore the linked CancellationToken and still
                // complete. A revoked admission must never release those rows.
                lostLease.Cancel();
                return new QueryExecutionWithFacts(
                    new QueryExecutionResult(
                        [new Dictionary<string, object?> { ["id"] = 98765 }],
                        1, TimeSpan.Zero, []),
                    SqlCoreInspection.GetQueryFacts("SELECT id FROM public.users", SqlAgentToolType.Postgres));
            });

        var result = await _proxy.Execute(
            JsonSerializer.SerializeToElement(new { }),
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.StartsWith("Error:", result);
        Assert.DoesNotContain("98765", result);
        _auditServiceMock.Verify(x => x.WriteEventAsync(
            "mcp.test_tool.executed", "test_tool", "success",
            It.IsAny<AuditEventContext>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    private sealed class RevocableTestLease(CancellationToken revoked) : IRevocableSqlExecutionLease
    {
        public CancellationToken RevocationToken => revoked;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private void SetupPostgresProvider()
    {
        var verificationConnection = new Mock<DbConnection>();
        verificationConnection
            .SetupGet(x => x.State)
            .Returns(System.Data.ConnectionState.Open);
        verificationConnection
            .SetupGet(x => x.ServerVersion)
            .Returns("17.5");
        verificationConnection
            .Setup(x => x.OpenAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var connections = new Mock<IDbConnectionFactory>();
        connections
            .Setup(x => x.Create("Host=localhost;Database=testdb"))
            .Returns(verificationConnection.Object);

        var provider = new Mock<ISqlProvider>();
        provider.SetupGet(p => p.Type).Returns(SqlAgentToolType.Postgres);
        provider.SetupGet(p => p.Connections).Returns(connections.Object);
        _providerFactoryMock
            .Setup(f => f.GetProvider(SqlAgentToolType.Postgres))
            .Returns(provider.Object);
    }


    private sealed class DecliningApprovalClient : IDmlApprovalClient
    {
        public bool SupportsElicitation => true;
        public int ElicitCount { get; private set; }

        public ValueTask<ElicitResult> ElicitAsync(
            ElicitRequestParams request,
            CancellationToken cancellationToken)
        {
            ElicitCount++;
            return ValueTask.FromResult(new ElicitResult { Action = "decline" });
        }
    }
}
