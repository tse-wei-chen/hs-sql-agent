using System.Security.Authentication;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using HsSqlAgent.SqlCore.Models;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Xunit;

namespace SqlAgent.Test.Providers;

public sealed class SqlServerTlsFixture : IAsyncLifetime
{
    private TlsFixtureCertificates? _certificates;
    private MsSqlContainer? _container;
    private const string Password = "FixtureOnly_Tls2026!";
    private TlsFixtureCertificates Certificates => _certificates ?? throw new InvalidOperationException("TLS fixture was not initialized.");

    public async ValueTask InitializeAsync()
    {
        _certificates = new TlsFixtureCertificates();
        // SQL Server 2022 Linux runs as UID 10001. Resource mapping sets
        // exact file paths and permissions before the official image starts.
        const string configuration = """
            [network]
            tlscert = /var/opt/mssql/hsql-server.pem
            tlskey = /var/opt/mssql/hsql-server.key
            tlsprotocols = 1.2
            forceencryption = 0
            """;
        _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-CU14-ubuntu-22.04")
            .WithPassword(Password)
            .WithResourceMapping(Encoding.UTF8.GetBytes(configuration + "\n"), FilePath.Of("/var/opt/mssql/mssql.conf"), uid: 10001)
            .WithResourceMapping(FilePath.Of(Certificates.ServerCertificate), FilePath.Of("/var/opt/mssql/hsql-server.pem"), uid: 10001)
            .WithResourceMapping(FilePath.Of(Certificates.ServerKey), FilePath.Of("/var/opt/mssql/hsql-server.key"),
                uid: 10001, fileMode: UnixFileModes.UserRead | UnixFileModes.UserWrite)
            .Build();
        try
        {
            await _container.StartAsync(TestContext.Current.CancellationToken);
        }
        catch (Exception error)
        {
            var (stdout, stderr) = await _container.GetLogsAsync();
            throw new InvalidOperationException("SQL Server TLS fixture startup failed.\n" + stdout + "\n" + stderr, error);
        }
    }

    internal string ConnectionString(string trust)
    {
        var container = _container ?? throw new InvalidOperationException("TLS fixture was not initialized.");
        var model = new BuildDbConnectionModelBase
        {
            Host = "tcp:localhost",
            Port = container.GetMappedPublicPort(1433).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Username = "sa",
            Password = Password,
            Database = "master"
        };
        var settings = new SqlConnectionStringBuilder(new MsSqlServerProvider().BuildConnectionString(model))
        {
            Pooling = false,
            ConnectTimeout = 10,
            ConnectRetryCount = 0
        };
        // Native exact-certificate matching is a separate trust mechanism
        // from CA/hostname validation; never set TrustServerCertificate=true.
        if (trust == "pin") settings.ServerCertificate = Certificates.ServerCertificate;
        if (trust == "wrong-pin") settings.ServerCertificate = Certificates.WrongRoot;
        return settings.ConnectionString;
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

public sealed class SqlServerTlsLiveTests(SqlServerTlsFixture fixture) : IClassFixture<SqlServerTlsFixture>
{
    [Fact]
    public async Task Mandatory_ExactCertificatePinNegotiatesEncryptedSession()
    {
        await AssertEncryptedSessionAsync();
    }

    [Theory]
    [InlineData("default")]
    [InlineData("wrong-pin")]
    public async Task Mandatory_RejectsUntrustedCertificateOrIncorrectPin(string trust)
    {
        var ct = TestContext.Current.CancellationToken;
        await AssertEncryptedSessionAsync();
        await using var connection = new MsSqlServerProvider().CreateConnection(fixture.ConnectionString(trust));
        var failure = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync(ct));
        Assert.True(HasCertificateFailure(failure), "Expected native certificate authentication rejection, not a generic connection failure.");
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
    }

    private async Task AssertEncryptedSessionAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new MsSqlServerProvider().CreateConnection(fixture.ConnectionString("pin"));
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT encrypt_option FROM sys.dm_exec_connections WHERE session_id = @@SPID";
        Assert.Equal("TRUE", Assert.IsType<string>(await command.ExecuteScalarAsync(ct)));
    }

    private static bool HasCertificateFailure(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is AuthenticationException && error.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
