using System.Security.Cryptography;
using System.Text;
using Auth.Service.Data;
using Auth.Service.Data.Entites;
using Auth.Service.Models;
using Auth.Service.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace Auth.Test.Services;

public class PasswordResetServiceTests
{
    [Fact]
    public async Task ResetAsync_UsesTokenOnlyOnce_AndRevokesSessions()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        var options = new DbContextOptionsBuilder<AuthContext>().UseSqlite(connection).Options;
        await using var context = new AuthContext(options);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);

        const string rawToken = "one-time-reset-token";
        var member = new Member
        {
            Mail = "user@test.com",
            NormalizedMail = "USER@TEST.COM",
            Username = "user",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("old-password")
        };
        context.Members.Add(member);
        context.PasswordResetTokens.Add(new PasswordResetToken
        {
            Member = member,
            TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))),
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });
        var session = new AuthSession
        {
            Member = member,
            CurrentRefreshTokenHash = new string('A', 64),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        context.AuthSessions.Add(session);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var service = new PasswordResetService(context, Options.Create(new PasswordResetSettings()));
        var request = new ResetPasswordRequest { Token = rawToken, NewPassword = "new-password" };
        await service.ResetAsync(request, TestContext.Current.CancellationToken);

        Assert.True(BCrypt.Net.BCrypt.Verify("new-password", member.PasswordHash));
        Assert.NotNull(session.RevokedAt);
        Assert.Equal(2, member.SecurityVersion);
        await Assert.ThrowsAsync<ArgumentException>(() => service.ResetAsync(request, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ResetAsync_StaleConcurrentRedemptionCannotOverwriteWinningPassword()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AuthContext>().UseSqlite(connection).Options;
        await using var winner = new AuthContext(options);
        await winner.Database.EnsureCreatedAsync(ct);

        const string rawToken = "concurrent-reset-token";
        var member = new Member
        {
            Mail = "concurrent@test.com",
            NormalizedMail = "CONCURRENT@TEST.COM",
            Username = "concurrent",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword("old-password")
        };
        winner.PasswordResetTokens.Add(new PasswordResetToken
        {
            Member = member,
            TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken))),
            ExpiresAt = DateTime.UtcNow.AddMinutes(5)
        });
        winner.AuthSessions.Add(new AuthSession
        {
            Member = member,
            CurrentRefreshTokenHash = new string('B', 64),
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        });
        await winner.SaveChangesAsync(ct);

        // Model an overlapping request that has already loaded the unconsumed token.
        // Separate EF change trackers make the stale-write race deterministic.
        await using var loser = new AuthContext(options);
        var stale = await loser.PasswordResetTokens.Include(x => x.Member).SingleAsync(ct);
        Assert.Null(stale.UsedAt);
        var settings = Options.Create(new PasswordResetSettings());
        await new PasswordResetService(winner, settings).ResetAsync(
            new ResetPasswordRequest { Token = rawToken, NewPassword = "winning-password" }, ct);
        await Assert.ThrowsAsync<ArgumentException>(() => new PasswordResetService(loser, settings).ResetAsync(
            new ResetPasswordRequest { Token = rawToken, NewPassword = "losing-password" }, ct));

        await using var verified = new AuthContext(options);
        var persisted = await verified.PasswordResetTokens.Include(x => x.Member).SingleAsync(ct);
        Assert.NotNull(persisted.UsedAt);
        Assert.True(BCrypt.Net.BCrypt.Verify("winning-password", persisted.Member.PasswordHash));
        Assert.Equal(2, persisted.Member.SecurityVersion);
        Assert.NotNull((await verified.AuthSessions.SingleAsync(ct)).RevokedAt);
    }
}
