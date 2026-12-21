using HsSqlAgent.Provider.Abstractions;
using System.Security.Authentication;
using HsSqlCore.Compiler.Models;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace SqlAgent.Test.Providers;

// A single TLS-enabled PostgreSQL container serves all trust cases. Certificates
// are generated for this fixture only; no private key or trust-store changes
// are committed, and no certificate validation callback is installed.
public sealed class PostgresVerifiedTlsFixture : IAsyncLifetime
{
    private TlsFixtureCertificates? _certificates;
    private PostgreSqlContainer? _container;
    private const string Database = "tls_contract";
    private const string Username = "tls_user";
    private const string Password = "fixture-only";

    private TlsFixtureCertificates Certificates => _certificates ?? throw new InvalidOperationException("TLS fixture was not initialized.");

    public async ValueTask InitializeAsync()
    {
        _certificates = new TlsFixtureCertificates();
        _container = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase(Database)
            .WithUsername(Username)
            .WithPassword(Password)
            .WithSsl(Certificates.ServerCertificate, Certificates.ServerKey, Certificates.TrustedRoot)
            .Build();
        await _container.StartAsync(TestContext.Current.CancellationToken);
    }

    public string ConnectionString(bool wrongHost = false, bool wrongRoot = false)
    {
        var container = _container ?? throw new InvalidOperationException("TLS fixture was not initialized.");
        var model = new BuildDbConnectionModelBase
        {
            Host = wrongHost ? "127.0.0.1" : "localhost",
            Port = container.GetMappedPublicPort(5432).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Username = Username,
            Password = Password,
            Database = Database,
            ExtraSettings = """{"SslMode":"VerifyFull"}"""
        };
        // Explicit trust anchor for the test deployment only. The provider's
        // VerifyFull and GSS policy are preserved; no OS trust-store mutation.
        return new NpgsqlConnectionStringBuilder(new PostgresProvider().BuildConnectionString(model))
        {
            RootCertificate = wrongRoot ? Certificates.WrongRoot : Certificates.TrustedRoot,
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

public sealed class PostgresVerifiedTlsLiveTests(PostgresVerifiedTlsFixture fixture)
    : IClassFixture<PostgresVerifiedTlsFixture>
{
    [Fact]
    public async Task VerifyFull_TrustedServerNegotiatesTls()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new PostgresProvider().CreateConnection(fixture.ConnectionString());
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ssl FROM pg_stat_ssl WHERE pid = pg_backend_pid()";
        Assert.True(Assert.IsType<bool>(await command.ExecuteScalarAsync(ct)));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task VerifyFull_RejectsWrongCaOrHostWithoutPlaintextFallback(bool wrongHost, bool wrongRoot)
    {
        var ct = TestContext.Current.CancellationToken;
        // Establish that the same physical server is healthy, and that both
        // negative addresses can reach it; a socket timeout is not TLS evidence.
        await using (var witness = new PostgresProvider().CreateConnection(fixture.ConnectionString()))
        {
            await witness.OpenAsync(ct);
            await using var command = witness.CreateCommand();
            command.CommandText = "SELECT ssl FROM pg_stat_ssl WHERE pid = pg_backend_pid()";
            Assert.True(Assert.IsType<bool>(await command.ExecuteScalarAsync(ct)));
        }

        await using var connection = new PostgresProvider().CreateConnection(fixture.ConnectionString(wrongHost, wrongRoot));
        var failure = await Assert.ThrowsAsync<NpgsqlException>(() => connection.OpenAsync(ct));
        Assert.True(HasAuthenticationFailure(failure), "Expected a certificate authentication failure, not a network error.");
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
    }

    private static bool HasAuthenticationFailure(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is AuthenticationException) return true;
        return false;
    }
}
