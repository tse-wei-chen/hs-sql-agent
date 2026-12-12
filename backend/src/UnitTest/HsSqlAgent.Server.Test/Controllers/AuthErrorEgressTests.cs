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
        var logger = new CapturingLogger();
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

    private sealed class CapturingLogger : ILogger<AuthController>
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
