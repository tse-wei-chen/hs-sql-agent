using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using Admin.Service.Data;
using Admin.Service.Services;
using Auth.Service.Data;
using Auth.Service.Models;
using Auth.Service.Services;
using HsSqlAgent.Server.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace HsSqlAgent.Server.Test.Controllers;

public sealed class AuthErrorEgressTests
{
    private const string Canary = "fixture-only-opaque-secret-value";

    [Theory]
    [InlineData("sign-in-invalid", 400, "admin.signin")]
    [InlineData("sign-in-denied", 403, "admin.signin")]
    [InlineData("sign-up", 400, "admin.signup")]
    [InlineData("refresh", 401, "admin.sessions.refresh-rejected")]
    [InlineData("forgot-password", 202, null)]
    public async Task CredentialFailure_DoesNotExposeExceptionToResponseAuditOrLogger(
        string operation, int status, string? auditAction)
    {
        var ct = TestContext.Current.CancellationToken;
        Exception fault = operation switch
        {
            "sign-in-denied" or "refresh" => new UnauthorizedAccessException(Canary),
            "sign-up" => new InvalidOperationException(Canary),
            "forgot-password" => new IOException(Canary),
            _ => new ArgumentException(Canary)
        };
        // Only the data-store boundary is fault-injected. The credential
        // services and audit persistence are real; unused controller dependencies
        // are not involved in these public actions.
        var authStore = new Mock<IAuthContext>(MockBehavior.Strict);
        authStore.SetupGet(x => x.Members).Throws(fault);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var adminStore = new AdminContext(
            new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options);
        await adminStore.Database.EnsureCreatedAsync(ct);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new Claim[]
            {
                new(JwtRegisteredClaimNames.Sub, "1"),
                new(AuthService.SecurityVersionClaim, "1"),
                new(AuthService.SessionIdClaim, Guid.NewGuid().ToString()),
                new(JwtRegisteredClaimNames.Jti, "fixture-jti")
            }, "fixture"))
        };
        var logger = new CapturingLogger<AuthController>();
        var controller = new AuthController(
            logger,
            new AuthService(authStore.Object, Options.Create(new JwtSettings())),
            null!,
            new PasswordResetService(authStore.Object, Options.Create(new PasswordResetSettings())),
            null!, null!, Options.Create(new EnterpriseIdentitySettings()),
            new AuditService(adminStore, new HttpContextAccessor { HttpContext = http }),
            null!)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        var result = operation switch
        {
            "sign-up" => await controller.SignUp(new SignUpRequest { Email = "user@example.test", Password = "fixture-password" }),
            "refresh" => await controller.RefreshTokenAsync(ct),
            "forgot-password" => await controller.ForgotPasswordAsync(new ForgotPasswordRequest { Email = "user@example.test" }, ct),
            _ => await controller.SignIn(new SignInRequest { Email = "user@example.test", Password = "fixture-password" })
        };
        Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
        if (result is ObjectResult response)
        {
            var json = JsonSerializer.Serialize(response.Value);
            Assert.DoesNotContain(Canary, json, StringComparison.Ordinal);
            if (operation == "refresh") Assert.Contains("session_invalid", json, StringComparison.Ordinal);
            if (operation == "forgot-password")
                Assert.Contains("If the account exists, password reset instructions will be sent.", json, StringComparison.Ordinal);
        }
        var entry = Assert.Single(logger.Entries);
        Assert.Null(entry.Exception);
        Assert.DoesNotContain(Canary, entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, entry.Properties, StringComparison.Ordinal);
        var audit = await adminStore.AuditLogs.AsNoTracking().ToListAsync(ct);
        if (auditAction is null) Assert.Empty(audit);
        else
        {
            var item = Assert.Single(audit);
            Assert.Equal(auditAction, item.Action);
            Assert.Equal("failed", item.Result);
            Assert.NotNull(item.Detail);
            Assert.DoesNotContain(Canary, item.Detail, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("create", 400, "admin.users.create", "Create user failed.")]
    [InlineData("roles", 400, "admin.users.roles.update", "Invalid user roles request.")]
    [InlineData("delete-missing", 404, "admin.users.delete", "Member not found.")]
    [InlineData("status", 400, "admin.users.status.update", "Update user status failed.")]
    [InlineData("password-required", 404, null, "Member not found.")]
    public async Task MemberFailure_UsesSafeOperationMessage(
        string operation, int status, string? auditAction, string message)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var authConnection = new SqliteConnection("Data Source=:memory:");
        await authConnection.OpenAsync(ct);
        await using var authDb = new AuthContext(
            new DbContextOptionsBuilder<AuthContext>().UseSqlite(authConnection).Options);
        await authDb.Database.EnsureCreatedAsync(ct);
        var fault = new Mock<IAuthContext>(MockBehavior.Strict);
        fault.SetupGet(x => x.Members).Throws(operation == "roles"
            ? new ArgumentException(Canary) : new InvalidOperationException(Canary));
        var service = new MemberService(operation == "delete-missing" ? authDb : fault.Object);

        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var adminStore = new AdminContext(
            new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options);
        await adminStore.Database.EnsureCreatedAsync(ct);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(JwtRegisteredClaimNames.Sub, "1")], "fixture"))
        };
        var logger = new CapturingLogger<MemberController>();
        var controller = new MemberController(logger, service, null!,
            new AuditService(adminStore, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        var result = operation switch
        {
            "create" => await controller.CreateMemberAsync(new CreateMemberRequest
                { Email = "user@example.test", Password = "fixture-password" }),
            "roles" => await controller.UpdateUserRolesAsync(2, new UpdateMemberRolesRequest(), ct),
            "delete-missing" => await controller.DeleteUserAsync(2, ct),
            "status" => await controller.UpdateUserStatusAsync(2, new UpdateMemberStatusRequest { IsActive = false }, ct),
            _ => await controller.SetPasswordChangeRequiredAsync(2, new RequirePasswordResetRequest { Required = true }, ct)
        };
        Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
        Assert.Equal(message, Assert.IsAssignableFrom<ObjectResult>(result).Value);
        await AssertSafeFailureAuditAsync(adminStore, logger, auditAction, message, ct);
    }

    [Theory]
    [InlineData("create", 400, "role.create", "Create role failed.")]
    [InlineData("update", 400, "role.update", "Update role failed.")]
    [InlineData("remove", 400, "role.remove", "Remove role failed. Review dependencies before retrying.")]
    [InlineData("dependencies", 404, null, "Role Not Found")]
    [InlineData("protected", 400, "role.create", "Cannot modify the built-in SuperUser role.")]
    public async Task RoleFailure_UsesSafeOperationMessage(
        string operation, int status, string? auditAction, string message)
    {
        var ct = TestContext.Current.CancellationToken;
        var fault = new Mock<IAuthContext>(MockBehavior.Strict);
        fault.SetupGet(x => x.Roles).Throws(operation is "create" or "remove"
            ? new IOException(Canary) : new InvalidOperationException(Canary));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var adminStore = new AdminContext(
            new DbContextOptionsBuilder<AdminContext>().UseSqlite(connection).Options);
        await adminStore.Database.EnsureCreatedAsync(ct);
        var http = new DefaultHttpContext();
        var logger = new CapturingLogger<RoleController>();
        var controller = new RoleController(logger, new RoleService(fault.Object),
            new AuditService(adminStore, new HttpContextAccessor { HttpContext = http }))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        var payload = new RolePayload { Name = operation == "protected" ? AuthService.SuperUserRoleName : "Operator" };
        var result = operation switch
        {
            "create" or "protected" => await controller.CreateRoleAsync(payload),
            "update" => await controller.UpdateRoleAsync(2, payload),
            "remove" => await controller.RemoveRoleAsync(2),
            _ => await controller.GetRoleDependenciesAsync(2)
        };
        Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
        Assert.Equal(message, Assert.IsAssignableFrom<ObjectResult>(result).Value);
        await AssertSafeFailureAuditAsync(adminStore, logger, auditAction, message, ct);
    }

    private static async Task AssertSafeFailureAuditAsync<T>(AdminContext adminStore,
        CapturingLogger<T> logger, string? auditAction, string message, CancellationToken ct)
    {
        var audit = await adminStore.AuditLogs.AsNoTracking().ToListAsync(ct);
        if (auditAction is null)
        {
            Assert.Empty(audit);
            Assert.Empty(logger.Entries);
            return;
        }
        var item = Assert.Single(audit);
        Assert.Equal(auditAction, item.Action);
        Assert.Equal("failed", item.Result);
        Assert.Equal(message, item.Detail);
        var entry = Assert.Single(logger.Entries);
        Assert.Null(entry.Exception);
        Assert.DoesNotContain(Canary, entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, entry.Properties, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("issue", 400)]
    [InlineData("rotate", 409)]
    [InlineData("revoke", 409)]
    public async Task ManagementKeyFailure_DoesNotExposeDataStoreException(string operation, int status)
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new Mock<IAdminContext>(MockBehavior.Strict);
        store.SetupGet(x => x.ManagementApiKeys).Throws(operation == "issue"
            ? new ArgumentException(Canary) : new InvalidOperationException(Canary));
        var controller = new ManagementApiKeysController(
            new HsSqlAgent.Server.Services.ManagementApiKeyService(store.Object),
            Mock.Of<Admin.Service.Interfaces.IAuditService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var result = operation switch
        {
            "issue" => await controller.Issue(new HsSqlAgent.Server.Services.ManagementApiKeyRequest(
                "fixture", DateTime.UtcNow.AddDays(1), ["/runtime/db-management.view"]) { GlobalAccess = true }, ct),
            "rotate" => await controller.Rotate(1, ct),
            _ => await controller.Revoke(1, ct)
        };
        Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeActionResult>(result).StatusCode);
        Assert.DoesNotContain(Canary, JsonSerializer.Serialize(Assert.IsAssignableFrom<ObjectResult>(result).Value));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(string Message, Exception? Exception, string Properties)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                ? JsonSerializer.Serialize(values.ToArray()) : "";
            Entries.Add((formatter(state, exception), exception, properties));
        }
    }
}
