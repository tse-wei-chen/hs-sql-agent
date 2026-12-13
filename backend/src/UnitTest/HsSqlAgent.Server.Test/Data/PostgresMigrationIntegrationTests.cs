using System.Data.Common;
using System.Text;
using Admin.Service.Data;
using Common.Interfaces;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Admin.Service.Data.Entites;
using Auth.Service.Data;
using Admin.Service.Interfaces;
using Admin.Service.Models;
using Admin.Service.Services;
using HsSqlAgent.Server.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Moq;
using Npgsql;
using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Xunit;

namespace HsSqlAgent.Server.Test.Data;

public sealed class PostgresMigrationFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:15-alpine")
        .WithDatabase("hsqlagent_migrations")
        .WithUsername("test_user")
        .WithPassword("TestPass123!")
        .WithCommand("-c", "fsync=off", "-c", "full_page_writes=off")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync() =>
        await _container.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

public sealed class PostgresMigrationIntegrationTests(PostgresMigrationFixture fixture)
    : IClassFixture<PostgresMigrationFixture>
{
    [Fact]
    public void V3ApprovalDrainMigration_RefusesUnsafeDowngrade()
    {
        var error = Assert.Throws<NotSupportedException>(() =>
        {
            _ = new HsSqlAgent.PostgresMigrations.Admin.V3ApprovalDrainGatePostgres().DownOperations;
        });
        Assert.Contains("one-way security migration", error.Message, StringComparison.Ordinal);
    }

    private static DmlApprovalRequestState NewLegacyPendingApproval() => new()
    {
        RequestId = "postgres-v2-late-worker",
        ApprovalFingerprint = new string('A', 64),
        EvidenceFingerprint = new string('B', 64),
        Status = "Pending",
        ProtectedExecutionPayload = "opaque-v2-pending",
        RequesterIdentity = "operator",
        TargetIdentity = "db-management:1",
        DatabaseProvider = "Postgres",
        DatabaseIdentity = "test",
        AccessKeyId = 1,
        DbManagementId = 1,
        RequiredToolName = "execute_dml_sql",
        StatementCount = 1,
        TotalAffectedRows = 1,
        CreatedAt = DateTime.UtcNow.AddMinutes(-1),
        UpdatedAt = DateTime.UtcNow,
        ExpiresAt = DateTime.UtcNow.AddMinutes(3)
    };

    [Fact]
    public async Task Migrations_ShouldApplyToRealPostgres_AndBeIdempotent()
    {
        var services = new ServiceCollection();
        services.AddHsSqlAgent(new HsSqlAgentServiceOptions
        {
            AdminDatabaseProvider = "Postgres",
            AdminConnectionString = fixture.ConnectionString,
            SecretProtection = Common.Services.TestSecrets.Create(),
            HmacSecretKey = "test-hmac-key-that-is-at-least-32-bytes",
            JwtSecretKey = "test-jwt-key-that-is-at-least-32-bytes"
        });

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var authContext = scope.ServiceProvider.GetRequiredService<AuthContext>();
        var adminContext = scope.ServiceProvider.GetRequiredService<AdminContext>();
        var cancellationToken = TestContext.Current.CancellationToken;

        await authContext.Database.MigrateAsync(cancellationToken);
        // Upgrade a real v2 schema containing consumed DML evidence, not
        // only a fresh empty database. The migration must not erase consent
        // or turn an OutcomeUnknown state back into executable Pending.
        await adminContext.GetService<IMigrator>().MigrateAsync(
            "20261018150000_AddManagementApiKeysPostgres", cancellationToken);
        // The published published-baseline schema already includes ManagementApiKeys.
        // Its credentials and permission scope must survive the v3 DML drain.
        var managementKey = new ManagementApiKey
        {
            Name = "published-baseline preserved operator key",
            KeyPrefix = "v2_legacy",
            KeyHash = new string('A', 64),
            PermissionsJson = "[\"runtime.read\"]",
            CreatedBy = "v2-operator",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddYears(1)
        };
        adminContext.ManagementApiKeys.Add(managementKey);
        await adminContext.SaveChangesAsync(cancellationToken);
        var originalKeyId = managementKey.Id;
        var consumed = new DmlApprovalRequestState
        {
            RequestId = "postgres-v2-upgrade",
            ApprovalFingerprint = new string('A', 64),
            EvidenceFingerprint = new string('B', 64),
            Status = "OutcomeUnknown",
            ProtectedExecutionPayload = "opaque-encrypted-v2-resume-record",
            RequesterIdentity = "operator:test",
            TargetIdentity = "db-management:1",
            DatabaseProvider = "Postgres",
            DatabaseIdentity = "test",
            AccessKeyId = 1,
            DbManagementId = 1,
            RequiredToolName = "execute_dml_sql",
            StatementCount = 1,
            TotalAffectedRows = 1,
            CreatedAt = DateTime.UtcNow.AddMinutes(-2),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddMinutes(3)
        };
        var pending = new DmlApprovalRequestState
        {
            RequestId = "postgres-v2-pending",
            ApprovalFingerprint = new string('C', 64),
            EvidenceFingerprint = new string('D', 64),
            Status = "Pending",
            ProtectedExecutionPayload = "opaque-encrypted-v2-pending",
            RequesterIdentity = "operator:test",
            TargetIdentity = "db-management:1",
            DatabaseProvider = "Postgres",
            DatabaseIdentity = "test",
            AccessKeyId = 1,
            DbManagementId = 1,
            RequiredToolName = "execute_dml_sql",
            StatementCount = 1,
            TotalAffectedRows = 1,
            CreatedAt = DateTime.UtcNow.AddMinutes(-2),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddMinutes(3)
        };
        var executing = new DmlApprovalRequestState
        {
            RequestId = "postgres-v2-executing",
            ApprovalFingerprint = new string('E', 64),
            EvidenceFingerprint = new string('F', 64),
            Status = "Executing",
            ProtectedExecutionPayload = "opaque-encrypted-v2-executing",
            RequesterIdentity = "operator:test",
            TargetIdentity = "db-management:1",
            DatabaseProvider = "Postgres",
            DatabaseIdentity = "test",
            AccessKeyId = 1,
            DbManagementId = 1,
            RequiredToolName = "execute_dml_sql",
            StatementCount = 1,
            TotalAffectedRows = 1,
            CreatedAt = DateTime.UtcNow.AddMinutes(-2),
            UpdatedAt = DateTime.UtcNow.AddMinutes(-1),
            ExpiresAt = DateTime.UtcNow.AddMinutes(3)
        };
        await LegacyDmlApprovalMigrationFixture.InsertAsync(adminContext, consumed, cancellationToken);
        await LegacyDmlApprovalMigrationFixture.InsertAsync(adminContext, pending, cancellationToken);
        await LegacyDmlApprovalMigrationFixture.InsertAsync(adminContext, executing, cancellationToken);

        // Fail-closed even when migrations are invoked directly without the
        // HsSqlAgent application startup checks.
        var blocked = await Record.ExceptionAsync(
            () => adminContext.Database.MigrateAsync(cancellationToken));
        Assert.NotNull(blocked);
        Assert.Contains("requires draining Pending/Executing", blocked.ToString(),
            StringComparison.OrdinalIgnoreCase);

        await adminContext.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"DmlApprovalRequests\" SET \"Status\" = {"Rejected"} WHERE \"RequestId\" = {pending.RequestId}", cancellationToken);
        Assert.NotNull(await Record.ExceptionAsync(
            () => adminContext.Database.MigrateAsync(cancellationToken)));

        // Simulates an independently verified terminal reconciliation. A
        // production operator must never blindly relabel an Executing request.
        await adminContext.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"DmlApprovalRequests\" SET \"Status\" = {"OutcomeUnknown"} WHERE \"RequestId\" = {executing.RequestId}", cancellationToken);
        await adminContext.Database.MigrateAsync(cancellationToken);
        var preserved = await adminContext.DmlApprovalRequests.AsNoTracking()
            .SingleAsync(x => x.RequestId == consumed.RequestId, cancellationToken);
        var preservedKey = await adminContext.ManagementApiKeys.AsNoTracking()
            .SingleAsync(x => x.Id == originalKeyId, cancellationToken);
        Assert.Equal("v2_legacy", preservedKey.KeyPrefix);
        Assert.Equal(new string('A', 64), preservedKey.KeyHash);
        Assert.Equal("[\"runtime.read\"]", preservedKey.PermissionsJson);
        Assert.Equal("v2-operator", preservedKey.CreatedBy);
        Assert.Equal("OutcomeUnknown", preserved.Status);
        Assert.Equal(consumed.EvidenceFingerprint, preserved.EvidenceFingerprint);
        Assert.Equal(consumed.ProtectedExecutionPayload, preserved.ProtectedExecutionPayload);
        Assert.Equal("Rejected", (await adminContext.DmlApprovalRequests.AsNoTracking()
            .SingleAsync(x => x.RequestId == pending.RequestId, cancellationToken)).Status);
        Assert.Equal("OutcomeUnknown", (await adminContext.DmlApprovalRequests.AsNoTracking()
            .SingleAsync(x => x.RequestId == executing.RequestId, cancellationToken)).Status);
        // Terminal v2 records are preserved with protocol 0; they must not
        // be promoted to Pending or Executing by legacy v2 SQL after upgrade.
        Assert.Equal(0, preserved.AdmissionProtocolVersion);
        var resurrect = await Record.ExceptionAsync(() =>
            adminContext.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"DmlApprovalRequests\" SET \"Status\" = {"Pending"} WHERE \"RequestId\" = {consumed.RequestId}",
                cancellationToken));
        Assert.NotNull(resurrect);

        // A pre-v3 worker omits AdmissionProtocolVersion entirely. Its
        // Pending write now fails at the database constraint, even when
        // it ignores every v3 application-level guard.
        var legacy = NewLegacyPendingApproval();
        Assert.NotNull(await Record.ExceptionAsync(() =>
            LegacyDmlApprovalMigrationFixture.InsertAsync(adminContext, legacy, cancellationToken)));

        // New v3 workers explicitly set the accepted protocol in the
        // same durable row and can continue to create Pending approvals.
        legacy.AdmissionProtocolVersion = 1;
        adminContext.DmlApprovalRequests.Add(legacy);
        await adminContext.SaveChangesAsync(cancellationToken);
        Assert.Equal(1, (await adminContext.DmlApprovalRequests.AsNoTracking()
            .SingleAsync(x => x.RequestId == legacy.RequestId, cancellationToken)).AdmissionProtocolVersion);

        Assert.NotEmpty(await authContext.Database.GetAppliedMigrationsAsync(cancellationToken));
        Assert.NotEmpty(await adminContext.Database.GetAppliedMigrationsAsync(cancellationToken));
        Assert.Empty(await authContext.Database.GetPendingMigrationsAsync(cancellationToken));
        Assert.Empty(await adminContext.Database.GetPendingMigrationsAsync(cancellationToken));

        // A second run exercises the same behavior used on every application startup.
        await authContext.Database.MigrateAsync(cancellationToken);
        await adminContext.Database.MigrateAsync(cancellationToken);
    }

    [Fact]
    public async Task GitOpsApply_UsesPostgresCompareAndSwapAcrossIndependentContexts()
    {
        // Share the existing container, but isolate this case from the historical
        // migration test, whose initial schema and seeded legacy rows must not change.
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Database = "hsqlagent_gitops"
        }.ConnectionString;
        var services = new ServiceCollection();
        services.AddHsSqlAgent(new HsSqlAgentServiceOptions
        {
            AdminDatabaseProvider = "Postgres",
            AdminConnectionString = connectionString,
            SecretProtection = Common.Services.TestSecrets.Create(),
            HmacSecretKey = "test-hmac-key-that-is-at-least-32-bytes",
            JwtSecretKey = "test-jwt-key-that-is-at-least-32-bytes"
        });

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AdminContext>();
        var ct = TestContext.Current.CancellationToken;
        await scope.ServiceProvider.GetRequiredService<AuthContext>().Database.MigrateAsync(ct);
        await context.Database.MigrateAsync(ct);
        var database = new DbManagement
        {
            Name = "gitops sales", SqlProvider = "Postgres",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        context.DbManagement.Add(database);
        await context.SaveChangesAsync(ct);

        const string originalSql = "SELECT id FROM customers WHERE id = {{id}}";
        const string changedSql = "SELECT name FROM customers WHERE id = {{id}}";
        var toolService = new CustomSqlToolService(context, new ConfigurationBuilder().Build());
        var tool = await toolService.CreateToolAsync(new CustomSqlTool
        {
            Name = "gitops_customer", Description = "Find customer", Type = "Query",
            SqlTemplate = originalSql, ParametersJson = """[{"name":"id","type":"number"}]""",
            DbManagementId = database.Id
        });
        var published = await toolService.PublishAsync(tool.Id, "author", ct);
        context.ChangeTracker.Clear();

        var audit = new Mock<IAuditService>();
        var databases = new Mock<IDbManagementService>();
        var metadata = new DbManagementVM { Id = database.Id, SqlProvider = "Postgres" };
        databases.Setup(x => x.GetDbByIdAsync(database.Id, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(metadata);
        var controller = new CustomSqlToolController(toolService, audit.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var policy = new SecurityPolicyRuntimeState();
        async Task<CustomToolGitOpsPlan> Plan(string sql) =>
            Assert.IsType<CustomToolGitOpsPlan>(Assert.IsType<OkObjectResult>(await controller.PlanGitOps(
                tool.Id, new CustomToolGitOpsRequest
                {
                    DbManagementId = database.Id,
                    Definition = new PortableCustomToolDefinition
                    {
                        Format = "hs-sql-agent.custom-tool", SchemaVersion = 1,
                        Name = tool.Name, Description = "Find customer", Type = "Query",
                        SqlTemplate = sql, Parameters = [new PortableCustomToolParameter { Name = "id", Type = "number" }]
                    }
                }, context, policy, databases.Object, ct)).Value);
        Task<IActionResult> Apply(CustomToolGitOpsPlan plan) => controller.ApplyGitOps(
            tool.Id, new CustomToolGitOpsRequest
            {
                DbManagementId = database.Id, Definition = plan.Desired, PlanToken = plan.PlanToken
            }, context, policy, databases.Object, ct);

        var first = await Plan(changedSql);
        Assert.Equal("UpdateDraft", first.Action);
        Assert.IsType<OkObjectResult>(await Apply(first));
        var next = await Plan(originalSql);
        Assert.Equal(changedSql, next.Current.SqlTemplate);
        Assert.Equal("UpdateDraft", next.Action);

        // This second context uses its own database connection. Commit a competing
        // edit after the controller reads the row, before its conditional UPDATE.
        await using var competingScope = provider.CreateAsyncScope();
        var competing = competingScope.ServiceProvider.GetRequiredService<AdminContext>();
        databases.Setup(x => x.GetDbByIdAsync(database.Id, false, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                Assert.Equal(1, await competing.CustomSqlTools.Where(x => x.Id == tool.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Description, "Concurrent edit"), ct));
                return metadata;
            });
        Assert.IsType<ConflictObjectResult>(await Apply(next));

        var saved = await competing.CustomSqlTools.AsNoTracking().SingleAsync(x => x.Id == tool.Id, ct);
        Assert.Equal("Concurrent edit", saved.Description);
        Assert.Equal(changedSql, saved.SqlTemplate);
        Assert.Equal(CustomSqlToolStatuses.Published, saved.Status);
        Assert.NotNull(published.PublishedRevisionId);
        Assert.Equal(published.PublishedRevisionId, saved.PublishedRevisionId);
        var revision = Assert.Single(await competing.CustomSqlToolRevisions.AsNoTracking()
            .Where(x => x.Id == saved.PublishedRevisionId).ToListAsync(ct));
        Assert.Equal(originalSql, revision.SqlTemplate);
    }

    [Fact]
    public async Task McpLifecycle_UpgradesExistingKeyAndRejectsStaleRotationOnPostgres()
    {
        // Reuse the physical migration fixture; only isolate the database.
        var connectionString = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            Database = "hsqlagent_mcp_lifecycle"
        }.ConnectionString;
        const string signingSecret = "test-hmac-key-that-is-at-least-32-bytes";
        const string rawKey = "legacy-key-preserved";
        var services = new ServiceCollection();
        services.AddHsSqlAgent(new HsSqlAgentServiceOptions
        {
            AdminDatabaseProvider = "Postgres",
            AdminConnectionString = connectionString,
            SecretProtection = Common.Services.TestSecrets.Create(),
            HmacSecretKey = signingSecret,
            JwtSecretKey = "test-jwt-key-that-is-at-least-32-bytes"
        });
        var ct = TestContext.Current.CancellationToken;
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<AdminContext>();
        await scope.ServiceProvider.GetRequiredService<AuthContext>().Database.MigrateAsync(ct);

        // Seed the actual pre-marker schema, not a model manufactured with EnsureCreated.
        var migrations = writer.Database.GetMigrations().ToArray();
        var markerIndex = Array.IndexOf(migrations, "20261213120000_McpKeyRotationMarkerPostgres");
        Assert.True(markerIndex > 0);
        await writer.GetService<IMigrator>().MigrateAsync(migrations[markerIndex - 1], ct);
        var hash = McpAccessKeyCacheKeys.ComputeKeyHash(rawKey, Encoding.UTF8.GetBytes(signingSecret));
        var expiry = DateTime.UtcNow.AddMinutes(5);
        await writer.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "McpAccessKeys" ("Name", "KeyPrefix", "KeyHash", "IsActive", "CreatedAt", "ExpiresAt", "AllowedTools")
            VALUES ({"legacy-mcp"}, {rawKey[..8]}, {hash}, {true}, {DateTime.UtcNow}, {expiry}, {"get_tables"})
            """, ct);
        await writer.Database.MigrateAsync(ct);
        var original = await writer.McpAccessKeys.SingleAsync(ct);
        Assert.Null(original.RotatedAt);
        Assert.Equal(hash, original.KeyHash);
        Assert.Equal("get_tables", original.AllowedTools);

        var commands = new AdmissionReadCounter();
        var readerOptions = new DbContextOptionsBuilder<AdminContext>().UseNpgsql(connectionString)
            .AddInterceptors(commands).Options;
        await using var reader = new AdminContext(readerOptions);
        var validator = new McpAccessKeyService(reader,
            Options.Create(new McpKeySettings { HmacSecretKey = signingSecret }),
            scope.ServiceProvider.GetRequiredService<ICryptoService>(),
            scope.ServiceProvider.GetRequiredService<ICacheService>(),
            scope.ServiceProvider.GetRequiredService<ISecurityPolicyRuntimeState>());
        var admitted = await validator.ValidateAsync(rawKey, ct);
        Assert.True(admitted.IsValid);
        Assert.Equal(1, commands.ReaderCount);

        // Both DbContexts have loaded the same persisted key. Its old expiry is
        // already shorter than the requested grace window; the marker must still change.
        await reader.McpAccessKeys.SingleAsync(x => x.Id == original.Id, ct);
        var issuer = scope.ServiceProvider.GetRequiredService<IMcpAccessKeyService>();
        var replacement = Assert.IsType<McpAccessKeyIssueResult>(await issuer.RotateKeyAsync(
            original.Id, new RotateMcpAccessKeyRequest { GracePeriodMinutes = 15 }, "winner", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => validator.RotateKeyAsync(
            original.Id, new RotateMcpAccessKeyRequest { GracePeriodMinutes = 15 }, "loser", ct));

        Assert.Equal(2, await writer.McpAccessKeys.AsNoTracking().CountAsync(ct));
        Assert.NotNull((await writer.McpAccessKeys.AsNoTracking().SingleAsync(x => x.Id == original.Id, ct)).RotatedAt);
        Assert.True((await issuer.ValidateAsync(replacement.PlaintextKey, ct)).IsValid);
        Assert.True(await issuer.RevokeKeyAsync(original.Id, "admin", ct));
        Assert.False((await validator.ValidateAsync(rawKey, ct)).IsValid);
    }

    private sealed class AdmissionReadCounter : DbCommandInterceptor
    {
        public int ReaderCount { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ReaderCount++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

}
