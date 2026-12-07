using Admin.Service.Data;
using Admin.Service.Data.Entites;
using Admin.Service.Interfaces;
using Admin.Service.Models;
using Admin.Service.Services;
using HsSqlAgent.Server.Controllers;
using HsSqlAgent.Server.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace HsSqlAgent.Server.Test.Controllers;

public class CustomToolGitOpsTests
{
    [Fact]
    public async Task PlanAndApply_ChangesDraftOnlyAndReplanningIsNoOp()
    {
        await using var fixture = await Fixture.CreateAsync();
        var plan = await fixture.PlanAsync("SELECT name FROM customers WHERE id = {{id}}");
        Assert.Equal("UpdateDraft", plan.Action);
        Assert.Equal("SELECT id FROM customers WHERE id = {{id}}", plan.Current.SqlTemplate);
        Assert.Equal("SELECT name FROM customers WHERE id = {{id}}", plan.Desired.SqlTemplate);
        Assert.Equal(plan.Current.SqlTemplate, (await fixture.ReadAsync()).SqlTemplate);
        var result = await fixture.ApplyAsync(plan.Desired, plan.PlanToken);
        Assert.Equal("UpdateDraft", Assert.IsType<CustomToolGitOpsPlan>(Assert.IsType<OkObjectResult>(result).Value).Action);
        var current = await fixture.ReadAsync();
        Assert.Equal(plan.Desired.SqlTemplate, current.SqlTemplate);
        Assert.Equal(CustomSqlToolStatuses.Published, current.Status);
        Assert.Equal(fixture.PublishedRevisionId, current.PublishedRevisionId);
        var revision = Assert.Single(await fixture.Context.CustomSqlToolRevisions.AsNoTracking().ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(plan.Current.SqlTemplate, revision.SqlTemplate);
        Assert.Equal("find_customer", (await fixture.Context.McpAccessKeys.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).AllowedTools);
        var repeated = await fixture.PlanAsync(plan.Desired.SqlTemplate);
        Assert.Equal("NoChange", repeated.Action);
        Assert.IsType<OkObjectResult>(await fixture.ApplyAsync(repeated.Desired, repeated.PlanToken));
        Assert.Equal(current.LastModifiedAt, (await fixture.ReadAsync()).LastModifiedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Apply_RejectsStalePlanAfterInteractiveDraftEdit(bool duringValidation)
    {
        await using var fixture = await Fixture.CreateAsync();
        var plan = await fixture.PlanAsync("SELECT name FROM customers WHERE id = {{id}}");
        if (duringValidation)
        {
            // The controller has already read the row when it asks for destination
            // metadata. A concurrent writer at this point must lose neither edit.
            fixture.Database.Setup(x => x.GetDbByIdAsync(1, false, It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    await fixture.Context.CustomSqlTools.Where(x => x.Id == fixture.ToolId)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Description, "Interactive edit"), TestContext.Current.CancellationToken);
                    return new DbManagementVM { Id = 1, SqlProvider = "Postgres" };
                });
        }
        else
        {
            await fixture.Context.CustomSqlTools.Where(x => x.Id == fixture.ToolId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Description, "Interactive edit"), TestContext.Current.CancellationToken);
        }
        Assert.IsType<ConflictObjectResult>(await fixture.ApplyAsync(plan.Desired, plan.PlanToken));
        Assert.Equal("Interactive edit", (await fixture.ReadAsync()).Description);
        fixture.Audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Apply_RejectsDifferentDesiredDefinitionThanReviewed()
    {
        await using var fixture = await Fixture.CreateAsync();
        var plan = await fixture.PlanAsync("SELECT name FROM customers WHERE id = {{id}}");
        Assert.IsType<ConflictObjectResult>(await fixture.ApplyAsync(
            Fixture.Definition("SELECT id, name FROM customers WHERE id = {{id}}"), plan.PlanToken));
        Assert.Equal(plan.Current.SqlTemplate, (await fixture.ReadAsync()).SqlTemplate);
        fixture.Audit.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(2, "find_customer")]
    [InlineData(1, "other_tool")]
    public async Task Plan_RejectsImplicitDatabaseOrIdentityChange(int databaseId, string name)
    {
        await using var fixture = await Fixture.CreateAsync();
        var result = await fixture.Controller.PlanGitOps(fixture.ToolId, new CustomToolGitOpsRequest
        {
            DbManagementId = databaseId, Definition = Fixture.Definition("SELECT id FROM customers WHERE id = {{id}}", name)
        }, fixture.Context, fixture.Policy, fixture.Database.Object, TestContext.Current.CancellationToken);
        Assert.IsType<ConflictObjectResult>(result);
        fixture.Audit.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Plan_RejectsInvalidSqlBeforeAnyMutation()
    {
        await using var fixture = await Fixture.CreateAsync();
        var result = await fixture.Controller.PlanGitOps(fixture.ToolId, new CustomToolGitOpsRequest
        {
            DbManagementId = 1, Definition = Fixture.Definition("SELECT FROM WHERE id = {{id}}")
        }, fixture.Context, fixture.Policy, fixture.Database.Object, TestContext.Current.CancellationToken);
        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal("SELECT id FROM customers WHERE id = {{id}}", (await fixture.ReadAsync()).SqlTemplate);
        fixture.Audit.VerifyNoOtherCalls();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection = new("Data Source=:memory:");
        public AdminContext Context { get; }
        public Mock<IAuditService> Audit { get; } = new();
        public Mock<IDbManagementService> Database { get; } = new();
        public SecurityPolicyRuntimeState Policy { get; } = new();
        public CustomSqlToolController Controller { get; }
        public int ToolId { get; private set; }
        public int? PublishedRevisionId { get; private set; }

        private Fixture()
        {
            Context = new AdminContext(new DbContextOptionsBuilder<AdminContext>().UseSqlite(_connection).Options);
            Controller = new CustomSqlToolController(new CustomSqlToolService(Context, new ConfigurationBuilder().Build()), Audit.Object)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            Database.Setup(x => x.GetDbByIdAsync(1, false, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DbManagementVM { Id = 1, SqlProvider = "Postgres" });
        }

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            var cancellationToken = TestContext.Current.CancellationToken;
            await fixture._connection.OpenAsync(cancellationToken);
            await fixture.Context.Database.EnsureCreatedAsync(cancellationToken);
            fixture.Context.DbManagement.Add(new DbManagement { Id = 1, Name = "sales", SqlProvider = "Postgres", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            fixture.Context.McpAccessKeys.Add(new McpAccessKey { Name = "reader", KeyPrefix = "key", KeyHash = "hash", DbManagementId = 1, AllowedTools = "find_customer", CreatedAt = DateTime.UtcNow });
            await fixture.Context.SaveChangesAsync(cancellationToken);
            var service = new CustomSqlToolService(fixture.Context, new ConfigurationBuilder().Build());
            var tool = await service.CreateToolAsync(new CustomSqlTool
            {
                Name = "find_customer", Description = "Find customer", Type = "Query",
                SqlTemplate = "SELECT id FROM customers WHERE id = {{id}}",
                ParametersJson = """[{"name":"id","type":"number"}]""", DbManagementId = 1
            });
            await service.PublishAsync(tool.Id, "author", cancellationToken);
            fixture.ToolId = tool.Id;
            fixture.PublishedRevisionId = tool.PublishedRevisionId;
            fixture.Context.ChangeTracker.Clear();
            return fixture;
        }

        public static PortableCustomToolDefinition Definition(string sql, string name = "find_customer") => new()
        {
            Format = "hs-sql-agent.custom-tool", SchemaVersion = 1, Name = name,
            Description = "Find customer", Type = "Query", SqlTemplate = sql,
            Parameters = [new PortableCustomToolParameter { Name = "id", Type = "number" }]
        };

        public async Task<CustomToolGitOpsPlan> PlanAsync(string sql)
            => Assert.IsType<CustomToolGitOpsPlan>(Assert.IsType<OkObjectResult>(await Controller.PlanGitOps(
                ToolId, new CustomToolGitOpsRequest { DbManagementId = 1, Definition = Definition(sql) },
                Context, Policy, Database.Object, TestContext.Current.CancellationToken)).Value);

        public Task<IActionResult> ApplyAsync(PortableCustomToolDefinition definition, string token)
            => Controller.ApplyGitOps(ToolId, new CustomToolGitOpsRequest
            {
                DbManagementId = 1, Definition = definition, PlanToken = token
            }, Context, Policy, Database.Object, TestContext.Current.CancellationToken);

        public Task<CustomSqlTool> ReadAsync()
            => Context.CustomSqlTools.AsNoTracking().SingleAsync(x => x.Id == ToolId, TestContext.Current.CancellationToken);

        public async ValueTask DisposeAsync()
        {
            await Context.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
