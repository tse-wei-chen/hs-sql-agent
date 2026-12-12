using System.Data;
using System.Security.Authentication;
using Admin.Service.Data;
using Auth.Service.Data;
using HsSqlAgent.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using SqlAgent.Test.Providers;
using Testcontainers.PostgreSql;
using Xunit;

namespace HsSqlAgent.Server.Test.Hosting;

public sealed class AdminStoreTlsFixture : IAsyncLifetime
{
    private TlsFixtureCertificates? _certificates;
    private PostgreSqlContainer? _container;
    private const string Database = "admin_tls";
    private const string Username = "tls_user";
    private const string Password = "FixtureOnly_AdminTls2026!";

    public async ValueTask InitializeAsync()
    {
        _certificates = new TlsFixtureCertificates();
        _container = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase(Database)
            .WithUsername(Username)
            .WithPassword(Password)
            .WithSsl(_certificates.ServerCertificate, _certificates.ServerKey, _certificates.TrustedRoot)
            .Build();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await _container.StartAsync(deadline.Token);
    }

    internal string ConnectionString(bool wrongHost = false, bool wrongRoot = false)
    {
        var container = _container ?? throw new InvalidOperationException("TLS fixture not initialized.");
        var certificates = _certificates ?? throw new InvalidOperationException("TLS certificates not initialized.");
        return new NpgsqlConnectionStringBuilder
        {
            Host = wrongHost ? "127.0.0.1" : "localhost",
            Port = container.GetMappedPublicPort(5432),
            Database = Database,
            Username = Username,
            Password = Password,
            SslMode = SslMode.VerifyFull,
            RootCertificate = wrongRoot ? certificates.WrongRoot : certificates.TrustedRoot,
            Pooling = false,
            Timeout = 10
        }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_container is not null) await _container.DisposeAsync();
        }
        finally
        {
            _certificates?.Dispose();
        }
    }
}

public sealed class AdminStoreTlsLiveTests(AdminStoreTlsFixture fixture) : IClassFixture<AdminStoreTlsFixture>
{
    [Fact]
    public async Task StrictStandardHost_AdminAndAuthNegotiateVerifiedTls()
    {
        await AssertEncryptedAsync();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task StrictStandardHost_AdminAndAuthRejectWrongTrustOrHost(bool wrongHost, bool wrongRoot)
    {
        await AssertEncryptedAsync();
        var ct = TestContext.Current.CancellationToken;
        await using var app = BuildHost(fixture.ConnectionString(wrongHost, wrongRoot));
        await using var scope = app.Services.CreateAsyncScope();
        foreach (var db in Contexts(scope.ServiceProvider))
        {
            var error = await Assert.ThrowsAsync<NpgsqlException>(() => db.Database.OpenConnectionAsync(ct));
            Assert.True(HasAuthenticationFailure(error), "Expected certificate authentication failure, not a network failure.");
            Assert.Equal(ConnectionState.Closed, db.Database.GetDbConnection().State);
        }
    }

    private async Task AssertEncryptedAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = BuildHost(fixture.ConnectionString());
        await using var scope = app.Services.CreateAsyncScope();
        foreach (var db in Contexts(scope.ServiceProvider))
        {
            await db.Database.OpenConnectionAsync(ct);
            try
            {
                await using var command = db.Database.GetDbConnection().CreateCommand();
                command.CommandText = "SELECT ssl FROM pg_stat_ssl WHERE pid = pg_backend_pid()";
                Assert.True(Assert.IsType<bool>(await command.ExecuteScalarAsync(ct)));
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    private static DbContext[] Contexts(IServiceProvider services) =>
        [services.GetRequiredService<AdminContext>(), services.GetRequiredService<AuthContext>()];

    private static bool HasAuthenticationFailure(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is AuthenticationException) return true;
        return false;
    }

    private static WebApplication BuildHost(string connectionString)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.Configuration["AdminDatabase:Provider"] = "Postgres";
        builder.Configuration["AdminDatabase:ConnectionString"] = connectionString;
        builder.Configuration["AdminDatabase:RequireTls"] = "true";
        builder.Configuration["JwtSettings:SecretKey"] = new string('J', 64);
        builder.Configuration["McpKeySettings:HmacSecretKey"] = new string('H', 64);
        var secrets = Common.Services.TestSecrets.Create();
        builder.Configuration["SecretProtection:DatabasePasswords:ActiveKeyId"] = "db-1";
        builder.Configuration["SecretProtection:DatabasePasswords:Keys:db-1"] = secrets.DatabasePasswords.Keys["db-1"];
        builder.Configuration["SecretProtection:DmlPayloads:ActiveKeyId"] = "dml-1";
        builder.Configuration["SecretProtection:DmlPayloads:Keys:dml-1"] = secrets.DmlPayloads.Keys["dml-1"];
        builder.Configuration["SecretProtection:DmlFingerprintKey"] = secrets.DmlFingerprintKey;
        builder.Configuration["Mcp:PublicEndpoint"] = "http://localhost:8080/mcp";
        builder.AddHsSqlAgentStandardHost();
        return builder.Build();
    }
}
