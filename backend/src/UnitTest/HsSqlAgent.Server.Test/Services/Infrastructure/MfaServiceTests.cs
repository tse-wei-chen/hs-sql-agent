using Auth.Service.Interfaces;
using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using Microsoft.Extensions.DependencyInjection;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Auth.Service.Data;
using Auth.Service.Data.Entites;
using Auth.Service.Models;
using HsSqlAgent.Server.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace HsSqlAgent.Server.Test.Services;

public class MfaServiceTests
{
    [Fact]
    public async Task Setup_AndRecoveryCode_AreOneTime()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var context = new AuthContext(new DbContextOptionsBuilder<AuthContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        var member = new Member { Mail = "admin@test.com", NormalizedMail = "ADMIN@TEST.COM", Username = "admin", PasswordHash = "hash" };
        context.Members.Add(member);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = new MfaService(context, new EphemeralDataProtectionProvider(), Options.Create(new EnterpriseIdentitySettings()));

        var setup = await service.BeginSetupAsync(member.Id, TestContext.Current.CancellationToken);
        var recoveryCodes = await service.ConfirmSetupAsync(member.Id, CurrentCode(setup.Secret), TestContext.Current.CancellationToken);

        Assert.Equal(10, recoveryCodes.Count);
        Assert.True(await service.VerifyAsync(member.Id, recoveryCodes.First(), TestContext.Current.CancellationToken));
        Assert.False(await service.VerifyAsync(member.Id, recoveryCodes.First(), TestContext.Current.CancellationToken));
        var status = await service.GetStatusAsync(member.Id, TestContext.Current.CancellationToken);
        Assert.True(status.Enabled);
        Assert.Equal(9, status.RecoveryCodesRemaining);
    }

    [Fact]
    public async Task ConfiguredMfa_MigratesLegacySecretAndSurvivesRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        await using var context = new AuthContext(new DbContextOptionsBuilder<AuthContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync(ct);
        var member = new Member { Mail = "admin@test.com", NormalizedMail = "ADMIN@TEST.COM", Username = "admin", PasswordHash = "hash" };
        context.Members.Add(member);
        await context.SaveChangesAsync(ct);
        var host = new EphemeralDataProtectionProvider();
        var legacy = new MfaService(context, host, Options.Create(new EnterpriseIdentitySettings()));
        var setup = await legacy.BeginSetupAsync(member.Id, ct);
        await legacy.ConfirmSetupAsync(member.Id, CurrentCode(setup.Secret), ct);
        var original = member.MfaSecretProtected;
        try
        {
            ServiceProvider Build(IDataProtectionProvider hostProvider, bool allowLegacy)
            {
                var services = new ServiceCollection();
                services.AddLogging();
                services.AddSingleton(hostProvider);
                services.AddHsSqlAgentCore(new HsSqlAgentServiceOptions
                {
                    AdminConnectionString = "Data Source=:memory:",
                    SecretProtection = Common.Services.TestSecrets.Create(),
                    HmacSecretKey = "test-hmac-key-that-is-at-least-32-bytes",
                    JwtSecretKey = "test-jwt-key-that-is-at-least-32-bytes"
                }).AddHsSqlAgentBuiltInAuth(options =>
                {
                    options.EnterpriseIdentity.DataProtectionKeyPath = path;
                    options.EnterpriseIdentity.AllowLegacyMfaProtection = allowLegacy;
                });
                services.AddScoped<IAuthContext>(_ => new AuthContext(new DbContextOptionsBuilder<AuthContext>().UseSqlite(connection).Options));
                // No distributed cache required for this persistence regression.
                return services.BuildServiceProvider();
            }

            using var strict = Build(host, false);
            using var strictScope = strict.CreateScope();
            Assert.False(await strictScope.ServiceProvider.GetRequiredService<IMfaService>()
                .VerifyAsync(member.Id, CurrentCode(setup.Secret), ct));
            using var first = Build(host, true);
            using var firstScope = first.CreateScope();
            var migrated = firstScope.ServiceProvider.GetRequiredService<IMfaService>();
            Assert.False(await migrated.VerifyAsync(member.Id, "invalid", ct));
            await context.Entry(member).ReloadAsync(ct);
            Assert.Equal(original, member.MfaSecretProtected);
            Assert.True(await migrated.VerifyAsync(member.Id, CurrentCode(setup.Secret), ct));
            await context.Entry(member).ReloadAsync(ct);
            Assert.NotEqual(original, member.MfaSecretProtected);
            using var second = Build(new EphemeralDataProtectionProvider(), false);
            using var secondScope = second.CreateScope();
            Assert.True(await secondScope.ServiceProvider.GetRequiredService<IMfaService>()
                .VerifyAsync(member.Id, CurrentCode(setup.Secret), ct));
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }

    [Fact]
    public async Task RecoveryCode_ConcurrentRedemptionHasExactlyOneWinner()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(ct);
        var options = new DbContextOptionsBuilder<AuthContext>().UseSqlite(connection).Options;
        await using var winner = new AuthContext(options);
        await winner.Database.EnsureCreatedAsync(ct);
        var member = new Member { Mail = "race@test.com", NormalizedMail = "RACE@TEST.COM", Username = "race", PasswordHash = "hash" };
        winner.Members.Add(member);
        await winner.SaveChangesAsync(ct);
        var protection = new EphemeralDataProtectionProvider();
        var settings = Options.Create(new EnterpriseIdentitySettings());
        var first = new MfaService(winner, protection, settings);
        var setup = await first.BeginSetupAsync(member.Id, ct);
        var code = (await first.ConfirmSetupAsync(member.Id, CurrentCode(setup.Secret), ct)).First();

        // Interleave at the database save boundary after the losing request has read the code.
        var interleave = new BeforeRecoverySave(async token =>
            Assert.True(await first.VerifyAsync(member.Id, code, token)));
        var loserOptions = new DbContextOptionsBuilder<AuthContext>().UseSqlite(connection)
            .AddInterceptors(interleave).Options;
        await using var loser = new AuthContext(loserOptions);
        var second = new MfaService(loser, protection, settings);
        Assert.False(await second.VerifyAsync(member.Id, code, ct));
        Assert.True(interleave.Invoked);

        await using var verified = new AuthContext(options);
        Assert.Equal(1, await verified.MfaRecoveryCodes.CountAsync(x => x.MemberId == member.Id && x.UsedAt != null, ct));
        Assert.Equal(9, await verified.MfaRecoveryCodes.CountAsync(x => x.MemberId == member.Id && x.UsedAt == null, ct));
    }

    private sealed class BeforeRecoverySave(Func<CancellationToken, Task> beforeSave) : SaveChangesInterceptor
    {
        public bool Invoked { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Invoked = true;
            await beforeSave(cancellationToken);
            return result;
        }
    }

    private static string CurrentCode(string base32)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>(); var buffer = 0; var bits = 0;
        foreach (var character in base32) { buffer = (buffer << 5) | alphabet.IndexOf(character); bits += 5; if (bits >= 8) { bytes.Add((byte)((buffer >> (bits - 8)) & 255)); bits -= 8; } }
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);
        var hash = HMACSHA1.HashData([.. bytes], counter);
        var offset = hash[^1] & 15;
        var value = (((hash[offset] & 127) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3]) % 1_000_000;
        return value.ToString("D6");
    }
}
