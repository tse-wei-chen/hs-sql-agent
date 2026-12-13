using Auth.Service.Data;
using Auth.Service.Data.Entites;
using Auth.Service.Interfaces;
using Auth.Service.Models;
using Auth.Service.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Auth.Test.Services;

public class EnterpriseIdentityServiceTests
{
    [Fact]
    public async Task ExternalLoginCode_CanOnlyBeExchangedOnce()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var context = new AuthContext(new DbContextOptionsBuilder<AuthContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        var auth = new Mock<IAuthService>();
        auth.Setup(x => x.BeginMemberSignInAsync(It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(new AuthResult { Email = "user@test.com" });
        var settings = Options.Create(new EnterpriseIdentitySettings { DefaultRoleNames = [] });
        var service = new EnterpriseIdentityService(context, auth.Object, settings);

        var code = await service.CreateExternalLoginCodeAsync("oidc", "subject-1", "user@test.com", "User", [], TestContext.Current.CancellationToken);
        var result = await service.ExchangeExternalLoginCodeAsync(code, TestContext.Current.CancellationToken);

        Assert.Equal("user@test.com", result.Email);
        Assert.Single(context.ExternalIdentities);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ExchangeExternalLoginCodeAsync(code, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExternalLoginCode_StaleRedemptionCannotCreateSecondSession()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AuthContext>().UseSqlite(connection).Options;
        await using var winner = new AuthContext(options);
        await winner.Database.EnsureCreatedAsync(ct);
        var jwt = Options.Create(new JwtSettings { SecretKey = new string('k', 64) });
        var settings = Options.Create(new EnterpriseIdentitySettings { AutoProvision = true, DefaultRoleNames = [] });
        var first = new EnterpriseIdentityService(winner, new AuthService(winner, jwt), settings);
        var code = await first.CreateExternalLoginCodeAsync("oidc", "subject-race", "race@test.com", "User", [], ct);

        await using var loser = new AuthContext(options);
        Assert.Null((await loser.ExternalLoginCodes.SingleAsync(ct)).UsedAt);
        var second = new EnterpriseIdentityService(loser, new AuthService(loser, jwt), settings);
        var result = await first.ExchangeExternalLoginCodeAsync(code, ct);
        Assert.False(string.IsNullOrEmpty(result.AccessToken));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => second.ExchangeExternalLoginCodeAsync(code, ct));

        await using var verified = new AuthContext(options);
        Assert.NotNull((await verified.ExternalLoginCodes.SingleAsync(ct)).UsedAt);
        Assert.Single(await verified.AuthSessions.ToListAsync(ct));
    }
}
