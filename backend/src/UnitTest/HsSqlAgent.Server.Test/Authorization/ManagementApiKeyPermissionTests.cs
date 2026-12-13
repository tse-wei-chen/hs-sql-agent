using Admin.Service.Data;
using Admin.Service.Models;
using HsSqlAgent.Server.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace HsSqlAgent.Server.Test.Authorization;

public sealed class ManagementApiKeyPermissionTests
{
    [Fact]
    public void Catalog_DeniesIdentitySecurityAndManagementKeyAdministration()
    {
        Assert.DoesNotContain(ManagementApiKeyPermissions.Grantable, p =>
            p.StartsWith("/auth/", StringComparison.Ordinal) ||
            p.StartsWith("/runtime/security.", StringComparison.Ordinal) ||
            p.Contains("management-api-keys", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => ManagementApiKeyPermissions.Validate(
            ["/auth/user.edit"]));
        Assert.Throws<ArgumentException>(() => ManagementApiKeyPermissions.Validate([]));
        Assert.Equal(["/runtime/custom-tools.create"],
            ManagementApiKeyPermissions.Validate(
                ["/runtime/custom-tools.create", "/runtime/custom-tools.create"]));
    }

    [Fact]
    public async Task Lifecycle_UsesIndependentHashedExpiringRevocableCredentials()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var options = new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options;
        await using var context = new AdminContext(options);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        var service = new ManagementApiKeyService(context);
        var ct = TestContext.Current.CancellationToken;
        var issued = await service.IssueAsync(new ManagementApiKeyRequest(
            "provisioner", DateTime.UtcNow.AddDays(1),
            ["/runtime/custom-tools.create", "/runtime/mcp-keys.create"]) { GlobalAccess = true }, "admin:1", ct);

        Assert.StartsWith("hsa_mgmt_", issued.PlaintextKey, StringComparison.Ordinal);
        Assert.DoesNotContain(issued.PlaintextKey,
            (await service.ListAsync(ct)).Single().KeyPrefix, StringComparison.Ordinal);
        Assert.NotEqual(issued.PlaintextKey, (await context.ManagementApiKeys.SingleAsync(ct)).KeyHash);
        Assert.NotNull(await service.ValidateAsync(issued.PlaintextKey, ct));
        Assert.Null(await service.ValidateAsync("hsql_mcp_" + issued.PlaintextKey, ct));
        Assert.Null(await service.ValidateAsync(issued.PlaintextKey + "x", ct));

        var rotated = await service.RotateAsync(issued.Key.Id, "admin:1", ct);
        Assert.NotNull(rotated);
        Assert.NotEqual(issued.PlaintextKey, rotated!.PlaintextKey);
        Assert.Null(await service.ValidateAsync(issued.PlaintextKey, ct));
        Assert.NotNull(await service.ValidateAsync(rotated.PlaintextKey, ct));
        Assert.True(await service.RevokeAsync(rotated.Key.Id, "admin:1", ct));
        Assert.Null(await service.ValidateAsync(rotated.PlaintextKey, ct));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Lifecycle_RejectsStaleConcurrentRotationOrRevocation(bool rotateWinner, bool rotateLoser)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options;
        await using var winner = new AdminContext(options);
        await winner.Database.EnsureCreatedAsync(ct);
        var service = new ManagementApiKeyService(winner);
        var issued = await service.IssueAsync(new("concurrent", DateTime.UtcNow.AddHours(1),
            ["/runtime/custom-tools.view"]) { GlobalAccess = true }, "issuer", ct);

        // An independently loaded row represents the exact stale-read
        // interleaving, without scheduling races or sleeps.
        await using var loser = new AdminContext(options);
        await loser.ManagementApiKeys.SingleAsync(x => x.Id == issued.Key.Id, ct);
        var staleService = new ManagementApiKeyService(loser);
        IssuedManagementApiKey? replacement = null;
        if (rotateWinner)
            replacement = await service.RotateAsync(issued.Key.Id, "winner", ct);
        else
            Assert.True(await service.RevokeAsync(issued.Key.Id, "winner", ct));

        if (rotateLoser)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                staleService.RotateAsync(issued.Key.Id, "loser", ct));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                staleService.RevokeAsync(issued.Key.Id, "loser", ct));

        await using var verify = new AdminContext(options);
        var rows = await verify.ManagementApiKeys.AsNoTracking().ToListAsync(ct);
        Assert.Equal(rotateWinner ? 2 : 1, rows.Count);
        var original = Assert.Single(rows, row => row.Id == issued.Key.Id);
        Assert.Equal("winner", original.RevokedBy);
        Assert.NotNull(original.RevokedAt);
        var verifier = new ManagementApiKeyService(verify);
        Assert.Null(await verifier.ValidateAsync(issued.PlaintextKey, ct));
        if (replacement is not null)
        {
            Assert.Equal(issued.Key.ExpiresAt, replacement.Key.ExpiresAt);
            Assert.Equal(issued.Key.Permissions, replacement.Key.Permissions);
            Assert.NotNull(await verifier.ValidateAsync(replacement.PlaintextKey, ct));
        }
    }

    [Fact]
    public async Task Validation_RejectsCorruptStoredPermissionJsonWithoutThrowing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var context = new AdminContext(
            new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync(ct);
        var service = new ManagementApiKeyService(context);
        var issued = await service.IssueAsync(new("corrupt", DateTime.UtcNow.AddHours(1),
            ["/runtime/custom-tools.view"]) { GlobalAccess = true }, null, ct);
        var row = await context.ManagementApiKeys.SingleAsync(ct);
        row.PermissionsJson = "{malformed";
        await context.SaveChangesAsync(ct);
        Assert.Null(await service.ValidateAsync(issued.PlaintextKey, ct));
    }

    [Fact]
    public async Task Scope_RequiresExplicitAuthorityAndPreservesBoundedGrantDuringRotation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var context = new AdminContext(
            new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync(ct);
        var database = new Admin.Service.Data.Entites.DbManagement { Name = "Scoped target" };
        context.DbManagement.Add(database);
        await context.SaveChangesAsync(ct);
        var service = new ManagementApiKeyService(context);
        var request = new ManagementApiKeyRequest("bounded", DateTime.UtcNow.AddHours(1),
            ["/runtime/db-management.view"]);
        await Assert.ThrowsAsync<ArgumentException>(() => service.IssueAsync(request, null, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => service.IssueAsync(
            request with { GlobalAccess = true, DatabaseIds = [database.Id] }, null, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => service.IssueAsync(
            request with { DatabaseIds = [database.Id], Permissions = ["/runtime/mcp-keys.create"] }, null, ct));
        var issued = await service.IssueAsync(request with { DatabaseIds = [database.Id] }, null, ct);
        var validated = Assert.IsType<ValidManagementApiKey>(await service.ValidateAsync(issued.PlaintextKey, ct));
        Assert.False(validated.GlobalAccess);
        Assert.Equal(new[] { database.Id }, validated.DatabaseIds);
        var rotated = Assert.IsType<IssuedManagementApiKey>(await service.RotateAsync(issued.Key.Id, null, ct));
        Assert.Equal(new[] { database.Id }, rotated.Key.DatabaseIds);
        Assert.False(rotated.Key.GlobalAccess);
        Assert.Null(await service.ValidateAsync(issued.PlaintextKey, ct));

        // Legacy permission arrays never become implicit global grants.
        var row = await context.ManagementApiKeys.SingleAsync(x => x.Id == rotated.Key.Id, ct);
        row.PermissionsJson = "[\"/runtime/db-management.view\"]";
        await context.SaveChangesAsync(ct);
        Assert.Null(await service.ValidateAsync(rotated.PlaintextKey, ct));
        Assert.True((await service.ListAsync(ct)).Single(x => x.Id == row.Id).RequiresReissue);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RotateAsync(row.Id, null, ct));
    }

    [Fact]
    public async Task Issue_RejectsMissingAndUnsafePermissionsAndExpiry()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var context = new AdminContext(
            new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        var service = new ManagementApiKeyService(context);
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<ArgumentException>(() => service.IssueAsync(
            new("invalid", DateTime.UtcNow.AddDays(1), ["/auth/role.edit"]), null, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => service.IssueAsync(
            new("expired", DateTime.UtcNow.AddDays(-1), ["/runtime/mcp-keys.create"]) { GlobalAccess = true }, null, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => service.IssueAsync(
            new("long lived", DateTime.UtcNow.AddDays(400), ["/runtime/mcp-keys.create"]) { GlobalAccess = true }, null, ct));
    }

    [Fact]
    public async Task ExplicitDelegation_PersistsVersionedCeilingAndSurvivesRotation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var db = new AdminContext(new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(ct);
        var database = new Admin.Service.Data.Entites.DbManagement { Name = "allowed" };
        db.DbManagement.Add(database);
        await db.SaveChangesAsync(ct);
        var service = new ManagementApiKeyService(db);
        var request = new ManagementApiKeyRequest("provisioner", DateTime.UtcNow.AddHours(2),
            ["/runtime/mcp-keys.create", "/runtime/mcp-keys.edit"])
        {
            DatabaseIds = [database.Id], McpDelegation = new(["get_tables"], ["public.orders"], 10, 60)
        };
        await Assert.ThrowsAsync<ArgumentException>(() => service.IssueAsync(
            request with { GlobalAccess = true, DatabaseIds = null }, "human", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => service.IssueAsync(
            request with { McpDelegation = new(["execute_dml_sql"], ["public.orders"], 10, 60) }, "human", ct));
        var issued = await service.IssueAsync(request, "human", ct);
        var rotated = Assert.IsType<IssuedManagementApiKey>(await service.RotateAsync(issued.Key.Id, "human", ct));
        var valid = Assert.IsType<ValidManagementApiKey>(await service.ValidateAsync(rotated.PlaintextKey, ct));
        Assert.False(valid.GlobalAccess);
        Assert.Equal(new[] { database.Id }, valid.DatabaseIds);
        Assert.Equal(new[] { "get_tables" }, valid.McpDelegation!.Tools);
        Assert.Equal(new[] { "public.orders" }, valid.McpDelegation.Tables);
        Assert.Equal(10, valid.McpDelegation.PermitLimit);
        Assert.Equal(issued.Key.ExpiresAt, valid.ExpiresAt);
        var row = await db.ManagementApiKeys.SingleAsync(x => x.Id == rotated.Key.Id, ct);
        row.PermissionsJson = row.PermissionsJson.Replace("\"Version\":2", "\"Version\":1", StringComparison.Ordinal);
        await db.SaveChangesAsync(ct);
        Assert.Null(await service.ValidateAsync(rotated.PlaintextKey, ct));
    }

}
