using HsSqlAgent.Provider.Abstractions;
using System.Data.Common;
using System.Text.Json;
using Admin.Service.Data.Entites;
using Admin.Service.Interfaces;
using Admin.Service.Models;
using Common.Interfaces;
using HsSqlAgent.Server.Controllers;
using HsSqlAgent.Server.Models;
using HsSqlAgent.Server.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using SqlAgent.Service.Factories;
using SqlAgent.Service.Core.Execution;
using Xunit;

namespace HsSqlAgent.Server.Test.Controllers;

public class CustomSqlToolControllerTests
{
    private readonly Mock<ICustomSqlToolService> _toolServiceMock = new();
    private readonly Mock<IAuditService> _auditServiceMock = new();

    private CustomSqlToolController CreateController(TypedDmlRuntime? typedDmlRuntime = null)
    {
        var controller = new CustomSqlToolController(
            _toolServiceMock.Object, _auditServiceMock.Object, typedDmlRuntime: typedDmlRuntime)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
                {
                    User = new System.Security.Claims.ClaimsPrincipal(
                        new System.Security.Claims.ClaimsIdentity())
                }
            }
        };
        return controller;
    }

    [Fact]
    public void Templates_ReturnPortableDefinitionsWithExplicitSchemaAssumptions()
    {
        var controller = CreateController();
        var templates = GetTemplates(controller);
        Assert.Equal(6, templates.Count);
        Assert.Equal(templates.Count, templates.Select(t => t.Definition.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(4, templates.Count(t => t.Definition.Type == "Query"));
        Assert.Equal(2, templates.Count(t => t.Definition.Type == "DML"));
        Assert.All(templates, template =>
        {
            Assert.False(string.IsNullOrWhiteSpace(template.Title));
            Assert.False(string.IsNullOrWhiteSpace(template.RequiredSchema));
            Assert.Equal("hs-sql-agent.custom-tool", template.Definition.Format);
            Assert.Equal(1, template.Definition.SchemaVersion);
            Assert.NotEmpty(template.Definition.Parameters);
        });
        _toolServiceMock.VerifyNoOtherCalls();
        _auditServiceMock.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Postgres")]
    [InlineData("MySQL")]
    [InlineData("MsSqlServer")]
    public Task Templates_ImportOnServerDatabasesCreatesOnlyDrafts(string provider)
        => AssertTemplatesImportAsDrafts(provider);

    [Theory]
    [InlineData("Oracle")]
    [InlineData("Sqlite")]
    [InlineData("Firebird")]
    public Task Templates_ImportOnOtherSupportedDatabasesCreatesOnlyDrafts(string provider)
        => AssertTemplatesImportAsDrafts(provider);

    [Fact]
    public async Task Template_ImportedWithoutDestinationCannotCreateDraft()
    {
        var controller = CreateController();
        var definition = GetTemplates(controller).First().Definition;
        var db = new Mock<IDbManagementService>();
        var result = await controller.Import(new ImportCustomToolRequest
        {
            DbManagementId = 0, Definition = definition
        }, new Admin.Service.Services.SecurityPolicyRuntimeState(), db.Object, TestContext.Current.CancellationToken);
        Assert.IsType<BadRequestObjectResult>(result);
        db.VerifyNoOtherCalls();
        _toolServiceMock.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("UPDATE orders SET status = {{status}}", "UPDATE without WHERE")]
    [InlineData("UPDATE orders SET status = {{status}} WHERE 1 = 1", "provably TRUE")]
    public async Task Template_EditedToUnfilteredUpdateStillFailsClosed(string sql, string expectedDetail)
    {
        var controller = CreateController();
        var update = GetTemplates(controller).Single(t => t.Definition.Name == "update_order_status").Definition;
        var edited = new PortableCustomToolDefinition
        {
            Format = update.Format, SchemaVersion = update.SchemaVersion,
            Name = update.Name, Description = update.Description, Type = update.Type,
            SqlTemplate = sql,
            Parameters = update.Parameters.Where(p => p.Name == "status").ToArray()
        };
        var policy = new Admin.Service.Services.SecurityPolicyRuntimeState();
        policy.SetCurrent(new SecurityPolicyModel { RequireWhereForUpdate = true, AllowFullTableUpdate = false });
        var result = await controller.Import(new ImportCustomToolRequest
        {
            DbManagementId = 3, Definition = edited
        }, policy, CreateDbService(3).Object, TestContext.Current.CancellationToken);
        var rejected = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains(expectedDetail, JsonSerializer.Serialize(rejected.Value), StringComparison.OrdinalIgnoreCase);
        _toolServiceMock.VerifyNoOtherCalls();
        _auditServiceMock.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("UPDATE orders SET status = 'closed'", "UPDATE without WHERE")]
    [InlineData("DELETE FROM orders", "DELETE without WHERE")]
    [InlineData("DELETE FROM orders WHERE 1 = 1", "provably TRUE")]
    public async Task Publish_PolicyRejectedMutationReturnsValidationErrorWithoutPublishing(string sql, string expectedDetail)
    {
        var controller = CreateController();
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(7)).ReturnsAsync(new CustomSqlTool
        {
            Id = 7, Name = "change_orders", Description = "Draft", Type = "DML",
            SqlTemplate = sql, DbManagementId = 3
        });
        var policy = new Admin.Service.Services.SecurityPolicyRuntimeState();
        policy.SetCurrent(new SecurityPolicyModel
        {
            RequireWhereForUpdate = true, RequireWhereForDelete = true,
            AllowFullTableUpdate = false, AllowFullTableDelete = false
        });
        var result = await controller.Publish(7, policy, CreateDbService(3).Object, TestContext.Current.CancellationToken);
        var rejected = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains(expectedDetail, JsonSerializer.Serialize(rejected.Value), StringComparison.OrdinalIgnoreCase);
        _toolServiceMock.Verify(s => s.GetToolByIdAsync(7), Times.Once);
        _toolServiceMock.VerifyNoOtherCalls();
        _auditServiceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Rollback_PolicyRejectedHistoricalMutationDoesNotPublishRevision()
    {
        var controller = CreateController();
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(7)).ReturnsAsync(new CustomSqlTool
        {
            Id = 7, Name = "remove_orders", Description = "Current draft", Type = "DML",
            SqlTemplate = "DELETE FROM orders WHERE id = 7", DbManagementId = 3
        });
        _toolServiceMock.Setup(s => s.GetRevisionsAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CustomSqlToolRevision
            {
                Id = 8, CustomSqlToolId = 7, DbManagementId = 3, Name = "remove_orders",
                Description = "Historical revision", Type = "DML", SqlTemplate = "DELETE FROM orders"
            }]);
        var policy = new Admin.Service.Services.SecurityPolicyRuntimeState();
        policy.SetCurrent(new SecurityPolicyModel { RequireWhereForDelete = true, AllowFullTableDelete = false });
        var result = await controller.Rollback(7, 8, policy, CreateDbService(3).Object, TestContext.Current.CancellationToken);
        var rejected = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("DELETE without WHERE", JsonSerializer.Serialize(rejected.Value), StringComparison.OrdinalIgnoreCase);
        _toolServiceMock.Verify(s => s.GetToolByIdAsync(7), Times.Once);
        _toolServiceMock.Verify(s => s.GetRevisionsAsync(7, It.IsAny<CancellationToken>()), Times.Once);
        _toolServiceMock.VerifyNoOtherCalls();
        _auditServiceMock.VerifyNoOtherCalls();
    }

    private static IReadOnlyList<CustomToolTemplateDefinition> GetTemplates(CustomSqlToolController controller)
        => Assert.IsAssignableFrom<IReadOnlyList<CustomToolTemplateDefinition>>(
            Assert.IsType<OkObjectResult>(controller.GetTemplates()).Value);

    private async Task AssertTemplatesImportAsDrafts(string provider)
    {
        var controller = CreateController();
        var templates = GetTemplates(controller);
        var db = new Mock<IDbManagementService>();
        db.Setup(s => s.GetDbByIdAsync(3, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DbManagementVM { Id = 3, SqlProvider = provider });
        _toolServiceMock.Setup(s => s.CreateToolAsync(It.IsAny<CustomSqlTool>()))
            .ReturnsAsync((CustomSqlTool draft) => { draft.Id = 44; return draft; });
        foreach (var template in templates)
        {
            var result = await controller.Import(new ImportCustomToolRequest
            {
                DbManagementId = 3, Definition = template.Definition
            }, new Admin.Service.Services.SecurityPolicyRuntimeState(), db.Object, TestContext.Current.CancellationToken);
            Assert.True(result is CreatedAtActionResult,
                $"{provider}/{template.Definition.Name}: {JsonSerializer.Serialize((result as ObjectResult)?.Value)}");
            var draft = Assert.IsType<CustomSqlTool>(((CreatedAtActionResult)result).Value);
            Assert.Equal(template.Definition.Name, draft.Name);
            Assert.Equal(template.Definition.SqlTemplate, draft.SqlTemplate);
            Assert.Equal(3, draft.DbManagementId);
            Assert.Equal(CustomSqlToolStatuses.Draft, draft.Status);
            Assert.Null(draft.PublishedRevisionId);
            Assert.Null(draft.PublishedIdentity);
        }
        _toolServiceMock.Verify(s => s.CreateToolAsync(It.IsAny<CustomSqlTool>()), Times.Exactly(templates.Count));
        _toolServiceMock.VerifyNoOtherCalls();
        db.Verify(s => s.GetDbByIdAsync(3, false, It.IsAny<CancellationToken>()), Times.Exactly(templates.Count));
        db.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Export_UsesRequestedRevisionWithoutPortableBindingOrLifecycleMetadata()
    {
        var controller = CreateController();
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(7)).ReturnsAsync(new CustomSqlTool
        {
            Id = 7, Name = "draft_name", Description = "Draft", SqlTemplate = "SELECT 2",
            DbManagementId = 12, PublishedRevisionId = 8, Status = CustomSqlToolStatuses.Published
        });
        _toolServiceMock.Setup(s => s.GetRevisionsAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CustomSqlToolRevision
            {
                Id = 8, CustomSqlToolId = 7, DbManagementId = 99, Name = "published_name",
                Description = "Published", Type = "Query", SqlTemplate = "SELECT 1"
            }]);
        var result = Assert.IsType<OkObjectResult>(await controller.Export(7, 8, TestContext.Current.CancellationToken));
        var definition = Assert.IsType<PortableCustomToolDefinition>(result.Value);
        Assert.Equal("published_name", definition.Name);
        Assert.Equal("SELECT 1", definition.SqlTemplate);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(definition));
        Assert.Equal(7, json.RootElement.EnumerateObject().Count());
        Assert.Equal(1, definition.SchemaVersion);
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Export_UnknownRevisionDoesNotFallBackToDraft()
    {
        var controller = CreateController();
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(7)).ReturnsAsync(new CustomSqlTool { Id = 7 });
        _toolServiceMock.Setup(s => s.GetRevisionsAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Assert.IsType<NotFoundResult>(await controller.Export(7, 8, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Import_ValidDefinitionCreatesOnlyANewDestinationDraft()
    {
        var controller = CreateController();
        var db = CreateDbService(3);
        _toolServiceMock.Setup(s => s.CreateToolAsync(It.IsAny<CustomSqlTool>()))
            .ReturnsAsync((CustomSqlTool draft) => { draft.Id = 44; return draft; });
        var result = await controller.Import(new ImportCustomToolRequest
        {
            DbManagementId = 3, Definition = PortableDefinition("SELECT id FROM users WHERE id = {{id}}")
        }, new Admin.Service.Services.SecurityPolicyRuntimeState(), db.Object, TestContext.Current.CancellationToken);
        var created = Assert.IsType<CustomSqlTool>(Assert.IsType<CreatedAtActionResult>(result).Value);
        Assert.Equal(3, created.DbManagementId);
        Assert.Equal(CustomSqlToolStatuses.Draft, created.Status);
        Assert.Null(created.PublishedRevisionId);
        Assert.Null(created.PublishedIdentity);
        Assert.Equal(44, created.Id);
        _toolServiceMock.Verify(s => s.CreateToolAsync(It.IsAny<CustomSqlTool>()), Times.Once);
        _toolServiceMock.Verify(s => s.UpdateToolAsync(It.IsAny<CustomSqlTool>()), Times.Never);
        _toolServiceMock.Verify(s => s.PublishAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        db.Verify(s => s.GetDbByIdAsync(3, true, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(2, "SELECT id FROM users WHERE id = {{id}}")]
    [InlineData(1, "SELECT TOP 1 id FROM users WHERE id = {{id}}")]
    [InlineData(1, "SELECT id FROM users WHERE id = {{missing}}")]
    public async Task Import_UnsupportedVersionDialectOrParameterDoesNotPersist(int version, string sql)
    {
        var controller = CreateController();
        var result = await controller.Import(new ImportCustomToolRequest
        {
            DbManagementId = 3, Definition = PortableDefinition(sql, version)
        }, new Admin.Service.Services.SecurityPolicyRuntimeState(), CreateDbService(3).Object, TestContext.Current.CancellationToken);
        Assert.IsType<BadRequestObjectResult>(result);
        _toolServiceMock.Verify(s => s.CreateToolAsync(It.IsAny<CustomSqlTool>()), Times.Never);
    }

    [Theory]
    [InlineData("status", "\"Published\"")]
    [InlineData("publishedRevisionId", "123")]
    [InlineData("dbManagementId", "99")]
    public void ImportContract_RejectsForeignLifecycleAndDatabaseFields(string field, string value)
    {
        var json = JsonSerializer.Serialize(PortableDefinition("SELECT id FROM users WHERE id = {{id}}"));
        var injected = json[..^1] + ",\"" + field + "\":" + value + "}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PortableCustomToolDefinition>(injected));
    }

    private static PortableCustomToolDefinition PortableDefinition(string sql, int version = 1) => new()
    {
        Format = "hs-sql-agent.custom-tool", SchemaVersion = version, Name = "find_user",
        Description = "Find one user", Type = "Query", SqlTemplate = sql,
        Parameters = [new PortableCustomToolParameter { Name = "id", Type = "number" }]
    };

    [Fact]
    public async Task Publish_ShouldRejectSqlThatRuntimeParserCannotAccept()
    {
        var controller = CreateController();
        var tool = new CustomSqlTool
        {
            Id = 9,
            Name = "broken_query",
            Description = "Draft",
            Type = "Query",
            SqlTemplate = "not valid sql",
            DbManagementId = 1
        };
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(tool.Id)).ReturnsAsync(tool);
        var policy = new Mock<ISecurityPolicyRuntimeState>();
        policy.Setup(x => x.GetCurrent()).Returns(new SecurityPolicyModel());
        var dbService = new Mock<IDbManagementService>();
        dbService.Setup(x => x.GetDbByIdAsync(1, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DbManagementVM { Id = 1, SqlProvider = "Postgres" });

        var result = await controller.Publish(
            tool.Id,
            policy.Object,
            dbService.Object,
            TestContext.Current.CancellationToken);

        Assert.IsType<BadRequestObjectResult>(result);
        _toolServiceMock.Verify(
            s => s.PublishAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Publish_ShouldUseBoundDatabaseDialect()
    {
        var controller = CreateController();
        var tool = new CustomSqlTool
        {
            Id = 11,
            Name = "provider_query",
            Description = "Provider aware",
            Type = "Query",
            SqlTemplate = "SELECT TOP 1 id FROM users",
            DbManagementId = 2
        };
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(tool.Id)).ReturnsAsync(tool);
        _toolServiceMock.Setup(s => s.PublishAsync(tool.Id, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(tool);
        var policy = new Mock<ISecurityPolicyRuntimeState>();
        policy.Setup(x => x.GetCurrent()).Returns(new SecurityPolicyModel());
        var dbService = new Mock<IDbManagementService>();
        dbService.Setup(x => x.GetDbByIdAsync(2, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DbManagementVM { Id = 2, SqlProvider = "MsSqlServer" });

        var result = await controller.Publish(
            tool.Id,
            policy.Object,
            dbService.Object,
            TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        _toolServiceMock.Verify(
            s => s.PublishAsync(tool.Id, It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Publish_InsertValues_ShouldPassDefinitionValidation()
    {
        var controller = CreateController();
        var tool = new CustomSqlTool
        {
            Id = 12,
            Name = "insert_user",
            Description = "Insert one user",
            Type = "DML",
            SqlTemplate = "INSERT INTO public.users (id) VALUES ({{id}})",
            ParametersJson = """[{"name":"id","type":"number"}]""",
            DbManagementId = 3
        };
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(tool.Id)).ReturnsAsync(tool);
        _toolServiceMock.Setup(s => s.PublishAsync(tool.Id, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(tool);
        var policy = new Mock<ISecurityPolicyRuntimeState>();
        policy.Setup(x => x.GetCurrent()).Returns(new SecurityPolicyModel());
        var dbService = CreateDbService(3);

        var result = await controller.Publish(
            tool.Id,
            policy.Object,
            dbService.Object,
            TestContext.Current.CancellationToken);

        Assert.IsType<OkObjectResult>(result);
        _toolServiceMock.Verify(
            s => s.PublishAsync(tool.Id, It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Publish_InsertSelect_ShouldRemainFailClosed()
    {
        var controller = CreateController();
        var tool = new CustomSqlTool
        {
            Id = 13,
            Name = "copy_users",
            Description = "Copy users",
            Type = "DML",
            SqlTemplate = "INSERT INTO public.users (id) SELECT id FROM public.pending_users",
            DbManagementId = 3
        };
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(tool.Id)).ReturnsAsync(tool);
        var policy = new Mock<ISecurityPolicyRuntimeState>();
        policy.Setup(x => x.GetCurrent()).Returns(new SecurityPolicyModel());
        var dbService = CreateDbService(3);

        var result = await controller.Publish(
            tool.Id,
            policy.Object,
            dbService.Object,
            TestContext.Current.CancellationToken);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        var json = JsonSerializer.Serialize(badRequest.Value);
        Assert.Contains("INSERT ... SELECT", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fail-closed", json, StringComparison.OrdinalIgnoreCase);
        _toolServiceMock.Verify(
            s => s.PublishAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestExecute_Query_UsesTypedRuntime(bool providerFailure)
    {
        var controller = CreateController();
        var tool = new CustomSqlTool
        {
            Id = 10,
            Name = "find_user",
            Description = "Find one user",
            Type = "Query",
            SqlTemplate = "SELECT id FROM users WHERE id = {{id}}",
            ParametersJson = """[{"name":"id","type":"number"}]""",
            DbManagementId = 3
        };
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(tool.Id)).ReturnsAsync(tool);
        var dbService = CreateDbService(3);
        var crypto = CreateCrypto();
        var providerFactory = new Mock<ISqlProviderFactory>();
        var connectionStringFactory = new Mock<ISqlConnectionStringFactory>();
        ConfigureProviderFactories(providerFactory, connectionStringFactory);
        var runtimePolicy = new SecurityPolicyModel { QueryMaxRows = 50, QueryTimeoutSeconds = 15 };
        var policy = new Mock<ISecurityPolicyRuntimeState>();
        policy.Setup(x => x.GetCurrent()).Returns(runtimePolicy);
        var limiter = CreateLimiter();
        var typedQueryRuntime = new Mock<ITypedQueryRuntime>();
        var execution = typedQueryRuntime.Setup(x => x.ExecuteAsync(
                It.Is<ISqlProvider>(provider => provider.Type == SqlAgentToolType.Postgres),
                "connection",
                It.Is<string>(sql => sql.Contains("users", StringComparison.OrdinalIgnoreCase)),
                SqlAgentToolType.Postgres,
                runtimePolicy,
                null,
                It.IsAny<CancellationToken>()));
        if (providerFailure)
            execution.ThrowsAsync(new IOException("fixture-opaque-provider-secret"));
        else
            execution.ReturnsAsync(new QueryExecutionResult(
                [new Dictionary<string, object?> { ["id"] = 1 }],
                1,
                TimeSpan.Zero,
                []));

        var result = await controller.TestExecute(
            new CustomToolTestExecuteRequest(tool.Id, new Dictionary<string, object?> { ["id"] = 1 }),
            providerFactory.Object,
            connectionStringFactory.Object,
            dbService.Object,
            crypto.Object,
            Options.Create(new McpKeySettings { HmacSecretKey = new string('x', 32) }),
            policy.Object,
            limiter.Object,
            typedQueryRuntime.Object,
            TestContext.Current.CancellationToken);

        var response = Assert.IsType<OkObjectResult>(result);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(response.Value));
        Assert.Equal(!providerFailure, json.RootElement.GetProperty("success").GetBoolean());
        if (providerFailure)
        {
            Assert.Equal("Query execution failed. Check server diagnostics.", json.RootElement.GetProperty("error").GetString());
            Assert.DoesNotContain("fixture-opaque-provider-secret", json.RootElement.GetRawText());
            _auditServiceMock.Verify(x => x.WriteLogAsync("tool.custom.test-executed", "10", "failed",
                It.Is<string?>(detail => detail != null && !detail.Contains("fixture-opaque-provider-secret")),
                It.IsAny<CancellationToken>()), Times.Once);
        }
        typedQueryRuntime.VerifyAll();
    }

    [Theory]
    [InlineData(0)] // successful read-only inspection
    [InlineData(1)] // lease already revoked
    [InlineData(2)] // driver returns after revocation during profile discovery
    [InlineData(3)] // driver returns after revocation during preview
    public async Task TestExecute_InsertValues_RespectsInspectionAdmission(int revokeAt)
    {
        var productionStore = new Mock<IDmlApprovalChallengeStore>(MockBehavior.Strict);
        var evidenceObserver = new Mock<ISqlCompileEvidenceObserver>();
        var controller = CreateController(new TypedDmlRuntime(
            challengeStore: productionStore.Object, compileEvidenceObserver: evidenceObserver.Object));
        using var revocation = new CancellationTokenSource();
        if (revokeAt == 1) revocation.Cancel();
        controller.ControllerContext.HttpContext.User =
            new System.Security.Claims.ClaimsPrincipal(
                new System.Security.Claims.ClaimsIdentity(
                    [new System.Security.Claims.Claim("sub", "admin-test")],
                    "test"));
        var tool = new CustomSqlTool
        {
            Id = 14,
            Name = "insert_user",
            Description = "Insert one user",
            Type = "DML",
            SqlTemplate = "INSERT INTO public.users (id) VALUES ({{id}})",
            ParametersJson = """[{"name":"id","type":"number"}]""",
            DbManagementId = 3
        };
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(tool.Id)).ReturnsAsync(tool);
        var dbService = CreateDbService(3);
        var crypto = CreateCrypto();
        var providerFactory = new Mock<ISqlProviderFactory>();
        var connectionStringFactory = new Mock<ISqlConnectionStringFactory>();
        var metadata = new Mock<IProviderMetadataReader>(MockBehavior.Strict);
        var verificationConnection = new Mock<DbConnection>();
        verificationConnection.SetupGet(x => x.State).Returns(System.Data.ConnectionState.Open);
        verificationConnection.SetupGet(x => x.ServerVersion).Returns("17.5");
        var opens = 0;
        CancellationToken lastOpenToken = default;
        verificationConnection.Setup(x => x.OpenAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(token =>
            {
                lastOpenToken = token;
                opens++;
                if (revokeAt == opens + 1) revocation.Cancel();
                return Task.CompletedTask; // deliberately ignores cancellation
            });
        var connections = new Mock<IDbConnectionFactory>(MockBehavior.Strict);
        connections.Setup(x => x.Create("connection")).Returns(verificationConnection.Object);
        var provider = new Mock<ISqlProvider>();
        provider.SetupGet(x => x.Type).Returns(SqlAgentToolType.Postgres);
        provider.SetupGet(x => x.Metadata).Returns(metadata.Object);
        provider.SetupGet(x => x.Connections).Returns(connections.Object);
        providerFactory.Setup(x => x.GetProvider(SqlAgentToolType.Postgres)).Returns(provider.Object);
        connectionStringFactory.Setup(x => x.BuildConnectionString(
                SqlAgentToolType.Postgres,
                It.IsAny<BuildDbConnectionModelBase>()))
            .Returns("connection");
        var policy = new Mock<ISecurityPolicyRuntimeState>();
        policy.Setup(x => x.GetCurrent()).Returns(new SecurityPolicyModel { DmlMaxAffectedRows = 1 });
        var limiter = CreateLimiter();
        limiter.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RevocableInspectionLease(revocation.Token));
        var typedQueryRuntime = new Mock<ITypedQueryRuntime>(MockBehavior.Strict);

        var result = await controller.TestExecute(
            new CustomToolTestExecuteRequest(tool.Id, new Dictionary<string, object?> { ["id"] = 1 }),
            providerFactory.Object,
            connectionStringFactory.Object,
            dbService.Object,
            crypto.Object,
            Options.Create(new McpKeySettings { HmacSecretKey = new string('x', 32) }),
            policy.Object,
            limiter.Object,
            typedQueryRuntime.Object,
            TestContext.Current.CancellationToken);

        var ok = Assert.IsType<OkObjectResult>(result);
        using var outer = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        Assert.Equal(revokeAt == 0, outer.RootElement.GetProperty("success").GetBoolean());
        if (revokeAt == 0)
        {
            var data = outer.RootElement.GetProperty("data").GetString();
            Assert.NotNull(data);
            using var preview = JsonDocument.Parse(data!);
            Assert.Equal("Insert", preview.RootElement.GetProperty("operation").GetString());
            Assert.Equal(1, preview.RootElement.GetProperty("affectedRows").GetInt32());
            Assert.False(preview.RootElement.GetProperty("committed").GetBoolean());
            evidenceObserver.Verify(x => x.Observe(It.Is<SqlCompileEvidence?>(e => e != null)), Times.Once());
        }
        else
        {
            Assert.False(outer.RootElement.TryGetProperty("data", out _));
            _auditServiceMock.Verify(x => x.WriteLogAsync(
                "tool.custom.test-executed", tool.Id.ToString(), "success",
                It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            if (revokeAt > 1) Assert.True(lastOpenToken.IsCancellationRequested);
        }

        connections.Verify(x => x.Create("connection"), Times.Exactly(revokeAt switch
        {
            1 => 0,
            2 => 1,
            _ => 2
        }));
        productionStore.VerifyNoOtherCalls();
        metadata.VerifyNoOtherCalls();
        typedQueryRuntime.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CreateTool_ShouldAllowIncompleteSqlAsDraft()
    {
        var controller = CreateController();
        var tool = new CustomSqlTool
        {
            Name = "bad_query",
            Description = "Bad query",
            Type = "Query",
            SqlTemplate = "not valid sql",
            DbManagementId = 1
        };
        _toolServiceMock.Setup(s => s.CreateToolAsync(tool)).ReturnsAsync(tool);

        var result = await controller.CreateTool(tool);

        Assert.IsType<CreatedAtActionResult>(result);
        _toolServiceMock.Verify(s => s.CreateToolAsync(tool), Times.Once);
    }

    [Fact]
    public async Task UpdateTool_ShouldAllowIncompleteDmlAsDraft()
    {
        var controller = CreateController();
        var tool = new CustomSqlTool
        {
            Id = 7,
            Name = "bad_dml",
            Description = "Bad DML",
            Type = "DML",
            SqlTemplate = "DELETE",
            DbManagementId = 1
        };
        _toolServiceMock.Setup(s => s.GetToolByIdAsync(7)).ReturnsAsync(tool);
        _toolServiceMock.Setup(s => s.UpdateToolAsync(tool)).ReturnsAsync(tool);

        var result = await controller.UpdateTool(tool.Id, tool);

        Assert.IsType<OkObjectResult>(result);
        _toolServiceMock.Verify(s => s.UpdateToolAsync(tool), Times.Once);
    }

    [Fact]
    public async Task CreateTool_ShouldSaveValidQueryDefinition()
    {
        var controller = CreateController();
        var tool = new CustomSqlTool
        {
            Name = "good_query",
            Description = "Good query",
            Type = "Query",
            SqlTemplate = "SELECT * FROM users",
            DbManagementId = 1
        };
        _toolServiceMock
            .Setup(s => s.CreateToolAsync(tool))
            .ReturnsAsync(tool);

        var result = await controller.CreateTool(tool);

        Assert.IsType<CreatedAtActionResult>(result);
        _toolServiceMock.Verify(s => s.CreateToolAsync(tool), Times.Once);
    }


    private static Mock<IDbManagementService> CreateDbService(int id)
    {
        var dbService = new Mock<IDbManagementService>();
        dbService.Setup(x => x.GetDbByIdAsync(id, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DbManagementVM { Id = id, SqlProvider = "Postgres" });
        dbService.Setup(x => x.GetDbByIdAsync(id, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DbManagementPwdVM
            {
                Id = id,
                SqlProvider = "Postgres",
                Host = "localhost",
                Database = "test",
                Username = "user",
                PasswordHash = "encrypted"
            });
        return dbService;
    }

    private static Mock<ICryptoService> CreateCrypto()
    {
        var crypto = new Mock<ICryptoService>();
        crypto.Setup(x => x.DecryptText("encrypted", It.IsAny<string>())).Returns("password");
        return crypto;
    }

    private static void ConfigureProviderFactories(
        Mock<ISqlProviderFactory> providerFactory,
        Mock<ISqlConnectionStringFactory> connectionStringFactory)
    {
        var provider = new Mock<ISqlProvider>();
        provider.SetupGet(x => x.Type).Returns(SqlAgentToolType.Postgres);
        providerFactory.Setup(x => x.GetProvider(SqlAgentToolType.Postgres)).Returns(provider.Object);
        connectionStringFactory.Setup(x => x.BuildConnectionString(
                SqlAgentToolType.Postgres,
                It.IsAny<BuildDbConnectionModelBase>()))
            .Returns("connection");
    }

    private sealed class RevocableInspectionLease(CancellationToken revoked) : IRevocableSqlExecutionLease
    {
        public CancellationToken RevocationToken => revoked;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static Mock<ISqlExecutionConcurrencyLimiter> CreateLimiter()
    {
        var limiter = new Mock<ISqlExecutionConcurrencyLimiter>();
        limiter.Setup(x => x.TryAcquireAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IAsyncDisposable>());
        return limiter;
    }
}
