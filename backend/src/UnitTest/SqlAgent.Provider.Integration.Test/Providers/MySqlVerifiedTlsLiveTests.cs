using HsSqlAgent.Provider.Abstractions;
using DotNet.Testcontainers.Builders;
using HsSqlCore.Compiler.Models;
using MySql.Data.MySqlClient;
using Testcontainers.MySql;
using Xunit;

namespace SqlAgent.Test.Providers;

public sealed class MySqlVerifiedTlsFixture : IAsyncLifetime
{
    private TlsFixtureCertificates? _certificates;
    private MySqlContainer? _container;
    private const string Database = "tls_contract";
    private const string Username = "tls_user";
    private const string Password = "fixture-only";
    private TlsFixtureCertificates Certificates => _certificates ?? throw new InvalidOperationException("TLS fixture was not initialized.");

    public async ValueTask InitializeAsync()
    {
        _certificates = new TlsFixtureCertificates(includeClient: true);
        // MySqlBuilder 4.16 has no native certificate setup. Stage the
        // generated files before startup, restrict key permissions, then use
        // the official entrypoint. Command flags survive its client config setup.
        _container = new MySqlBuilder("mysql:8.4")
            .WithDatabase(Database)
            .WithUsername(Username)
            .WithPassword(Password)
            .WithResourceMapping(FilePath.Of(Certificates.TrustedRoot), FilePath.Of("/tmp/hsql-root.pem"))
            .WithResourceMapping(FilePath.Of(Certificates.ServerCertificate), FilePath.Of("/tmp/hsql-server.pem"))
            .WithResourceMapping(FilePath.Of(Certificates.ServerKey), FilePath.Of("/tmp/hsql-server.key"))
            .WithEntrypoint("/bin/sh", "-ec",
                "mkdir -p /etc/hsql-tls; cp /tmp/hsql-root.pem /tmp/hsql-server.pem /tmp/hsql-server.key /etc/hsql-tls/; chown -R mysql:mysql /etc/hsql-tls; chmod 600 /etc/hsql-tls/hsql-server.key; exec docker-entrypoint.sh \"$@\"", "--")
            .WithCommand("mysqld", "--ssl-ca=/etc/hsql-tls/hsql-root.pem",
                "--ssl-cert=/etc/hsql-tls/hsql-server.pem", "--ssl-key=/etc/hsql-tls/hsql-server.key")
            .Build();
        try
        {
            await _container.StartAsync(TestContext.Current.CancellationToken);
        }
        catch (Exception error)
        {
            // Fixture-only credentials and generated certificates. Capture
            // the actual server startup failure before xUnit disposes it.
            var (stdout, stderr) = await _container.GetLogsAsync();
            throw new InvalidOperationException("MySQL TLS fixture startup failed.\n" + stdout + "\n" + stderr, error);
        }
    }

    internal string ConnectionString(bool wrongHost = false, bool wrongRoot = false)
    {
        var container = _container ?? throw new InvalidOperationException("TLS fixture was not initialized.");
        var model = new BuildDbConnectionModelBase
        {
            Host = wrongHost ? "127.0.0.1" : "localhost",
            Port = container.GetMappedPublicPort(3306).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Username = Username,
            Password = Password,
            Database = Database,
            ExtraSettings = """{"SslMode":"VerifyFull"}"""
        };
        // Private CA PEM path and client certificate/key are required by the
        // current MySql.Data validator. These are fixture-only native options.
        return new MySqlConnectionStringBuilder(new MySqlProvider().BuildConnectionString(model))
        {
            SslCa = wrongRoot ? Certificates.WrongRoot : Certificates.TrustedRoot,
            SslCert = Certificates.ClientCertificate,
            SslKey = Certificates.ClientKey,
            Pooling = false,
            ConnectionTimeout = 10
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

public sealed class MySqlVerifiedTlsLiveTests(MySqlVerifiedTlsFixture fixture)
    : IClassFixture<MySqlVerifiedTlsFixture>
{
    [Fact]
    public async Task VerifyFull_TrustedServerNegotiatesTls()
    {
        await AssertEncryptedSessionAsync();
    }

    [Theory]
    [InlineData(false, true, "The certificate authority (CA) does not match")]
    [InlineData(true, false, "The host name does not match the name on the certificate")]
    public async Task VerifyFull_RejectsWrongCaOrHostWithoutPlaintextFallback(bool wrongHost, bool wrongRoot, string expectedReason)
    {
        var ct = TestContext.Current.CancellationToken;
        await AssertEncryptedSessionAsync();
        await using var connection = new MySqlProvider().CreateConnection(fixture.ConnectionString(wrongHost, wrongRoot));
        var failure = await Record.ExceptionAsync(() => connection.OpenAsync(ct));
        Assert.NotNull(failure);
        Assert.Contains(expectedReason, failure.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
    }

    private async Task AssertEncryptedSessionAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = new MySqlProvider().CreateConnection(fixture.ConnectionString());
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SHOW SESSION STATUS LIKE 'Ssl_cipher'";
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.False(string.IsNullOrWhiteSpace(reader.GetString(1)));
    }
}
