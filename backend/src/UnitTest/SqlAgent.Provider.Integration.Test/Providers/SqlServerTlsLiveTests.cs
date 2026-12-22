using HsSqlAgent.Provider.Abstractions;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using HsSqlCore.Compiler.Models;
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

    internal X509Certificate2 LoadTrustedRoot() =>
        X509Certificate2.CreateFromPem(File.ReadAllText(Certificates.TrustedRoot));

    internal string ConnectionString(string trust, bool wrongHost = false)
    {
        var container = _container ?? throw new InvalidOperationException("TLS fixture was not initialized.");
        var model = new BuildDbConnectionModelBase
        {
            Host = wrongHost ? "tcp:127.0.0.1" : "tcp:localhost",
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

// A temporary CurrentUser root is visible to other tests running as this
// user. Do not run this collection concurrently with any other collection.
[CollectionDefinition("SQL Server TLS trust", DisableParallelization = true)]
public sealed class SqlServerTlsTrustCollection { }

[Collection("SQL Server TLS trust")]
public sealed class SqlServerTlsLiveTests(SqlServerTlsFixture fixture) : IClassFixture<SqlServerTlsFixture>
{
    [Fact]
    public async Task Mandatory_ExactCertificatePinNegotiatesEncryptedSession()
    {
        await AssertEncryptedSessionAsync();
    }

    [Fact]
    public async Task Mandatory_RejectsIncorrectPin()
    {
        var ct = TestContext.Current.CancellationToken;
        await AssertEncryptedSessionAsync();
        await using var connection = new MsSqlServerProvider().CreateConnection(fixture.ConnectionString("wrong-pin"));
        var failure = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync(ct));
        Assert.True(HasCertificateFailure(failure), "Expected native certificate authentication rejection, not a generic connection failure.");
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
    }

    [Fact]
    public async Task Mandatory_UsesCaTrustAndRejectsHostnameMismatch()
    {
        var ct = TestContext.Current.CancellationToken;
        await AssertEncryptedSessionAsync();
        // Demonstrate that the actual managed default rejects the server
        // BEFORE trusting this unique per-fixture CA. No pin or override.
        await using (var untrusted = new MsSqlServerProvider().CreateConnection(fixture.ConnectionString("default")))
        {
            var failure = await Assert.ThrowsAsync<SqlException>(() => untrusted.OpenAsync(ct));
            Assert.True(HasCertificateFailure(failure), "Expected certificate rejection before CA provisioning.");
            Assert.Equal(System.Data.ConnectionState.Closed, untrusted.State);
        }

        using var root = fixture.LoadTrustedRoot();
        using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadWrite);
        try
        {
            store.Add(root);
            // Same default provider settings, now with normal platform
            // trust and the matching DNS SAN. No ServerCertificate pin.
            await AssertEncryptedSessionAsync("default");

            await using var wrongHost = new MsSqlServerProvider().CreateConnection(fixture.ConnectionString("default", wrongHost: true));
            var error = await Assert.ThrowsAsync<SqlException>(() => wrongHost.OpenAsync(ct));
            // SqlClient localizes the policy flags into native diagnostic text.
            Assert.True(HasCertificateFailure(error), error.ToString());
            Assert.True(error.ToString().Contains("Certificate name mismatch.", StringComparison.OrdinalIgnoreCase), error.ToString());
            Assert.False(error.ToString().Contains("Certificate failed chain validation.", StringComparison.OrdinalIgnoreCase), error.ToString());
            Assert.Equal(System.Data.ConnectionState.Closed, wrongHost.State);
        }
        finally
        {
            store.Remove(root);
        }

        // Prove cleanup removes the trust decision, not merely the file.
        await using var afterCleanup = new MsSqlServerProvider().CreateConnection(fixture.ConnectionString("default"));
        var rejected = await Assert.ThrowsAsync<SqlException>(() => afterCleanup.OpenAsync(ct));
        Assert.True(HasCertificateFailure(rejected), "Expected certificate rejection after CA removal.");
        Assert.Equal(System.Data.ConnectionState.Closed, afterCleanup.State);
    }

    private async Task AssertEncryptedSessionAsync(string trust = "pin")
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new MsSqlServerProvider().CreateConnection(fixture.ConnectionString(trust));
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
