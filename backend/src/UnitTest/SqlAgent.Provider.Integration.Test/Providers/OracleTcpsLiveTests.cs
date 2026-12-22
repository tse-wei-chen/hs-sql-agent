using HsSqlAgent.Provider.Abstractions;
using System.Security.Authentication;
using HsSqlCore.Compiler.Models;
using Oracle.ManagedDataAccess.Client;
using Testcontainers.Oracle;
using Xunit;

namespace SqlAgent.Test.Providers;

// The full Oracle image includes native orapki; the existing slim image is
// intended for ordinary SQL tests. One server and two trust-only wallets.
public sealed class OracleTcpsFixture : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hsql-oracle-tcps-" + Guid.NewGuid().ToString("N"));
    private OracleContainer? _container;
    private const string Username = "tls_user";
    private const string Password = "FixtureOnly_Tls2026!";
    private const string Service = "FREEPDB1";

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        _container = new OracleBuilder("gvenzl/oracle-free:23.26.3-full-faststart")
            .WithUsername(Username)
            .WithPassword(Password)
            .WithPortBinding(2484, true)
            .Build();
        var ct = TestContext.Current.CancellationToken;
        await _container.StartAsync(ct);

        // Use the native wallet tool, not an SSL-terminating proxy. The
        // server key never leaves the container; only client trust wallets do.
        const string setup = """
            set -eu
            umask 077
            d=/tmp/hsql-tcps
            p=FixtureWallet_2026
            mkdir -p "$d"/ca "$d"/server "$d"/trusted "$d"/wrong "$d"/other
            orapki wallet create -wallet "$d/ca" -pwd "$p" -auto_login
            orapki wallet add -wallet "$d/ca" -pwd "$p" -dn "CN=HsSqlAgent fixture CA" -keysize 2048 -self_signed -validity 2 -sign_alg sha256
            orapki wallet export -wallet "$d/ca" -pwd "$p" -dn "CN=HsSqlAgent fixture CA" -cert "$d/ca.pem"
            orapki wallet create -wallet "$d/server" -pwd "$p" -auto_login
            orapki wallet add -wallet "$d/server" -pwd "$p" -dn "CN=localhost" -keysize 2048
            orapki wallet export -wallet "$d/server" -pwd "$p" -dn "CN=localhost" -request "$d/server.csr"
            orapki cert create -wallet "$d/ca" -pwd "$p" -request "$d/server.csr" -cert "$d/server.pem" -validity 1 -sign_alg sha256
            orapki wallet add -wallet "$d/server" -pwd "$p" -trusted_cert -cert "$d/ca.pem"
            orapki wallet add -wallet "$d/server" -pwd "$p" -user_cert -cert "$d/server.pem"
            orapki wallet create -wallet "$d/trusted" -pwd "$p" -auto_login
            orapki wallet add -wallet "$d/trusted" -pwd "$p" -trusted_cert -cert "$d/ca.pem"
            orapki wallet create -wallet "$d/other" -pwd "$p" -auto_login
            orapki wallet add -wallet "$d/other" -pwd "$p" -dn "CN=Unrelated fixture CA" -keysize 2048 -self_signed -validity 2 -sign_alg sha256
            orapki wallet export -wallet "$d/other" -pwd "$p" -dn "CN=Unrelated fixture CA" -cert "$d/other.pem"
            orapki wallet create -wallet "$d/wrong" -pwd "$p" -auto_login
            orapki wallet add -wallet "$d/wrong" -pwd "$p" -trusted_cert -cert "$d/other.pem"

            net="${TNS_ADMIN:-$ORACLE_HOME/network/admin}"
            lsnrctl stop
            cat > "$net/listener.ora" <<'EOF'
            LISTENER =
              (DESCRIPTION_LIST =
                (DESCRIPTION =
                  (ADDRESS = (PROTOCOL = TCP)(HOST = 0.0.0.0)(PORT = 1521))
                  (ADDRESS = (PROTOCOL = TCPS)(HOST = 0.0.0.0)(PORT = 2484))))
            WALLET_LOCATION = (SOURCE = (METHOD = FILE)(METHOD_DATA = (DIRECTORY = /tmp/hsql-tcps/server)))
            SSL_CLIENT_AUTHENTICATION = FALSE
            EOF
            cat >> "$net/sqlnet.ora" <<'EOF'

            WALLET_LOCATION = (SOURCE = (METHOD = FILE)(METHOD_DATA = (DIRECTORY = /tmp/hsql-tcps/server)))
            SSL_CLIENT_AUTHENTICATION = FALSE
            EOF
            lsnrctl start
            sqlplus -s / as sysdba <<'EOF'
            WHENEVER SQLERROR EXIT SQL.SQLCODE
            ALTER SYSTEM REGISTER;
            EXIT
            EOF
            lsnrctl services
            """;
        var result = await _container.ExecAsync(["bash", "-ec", setup], ct);
        Assert.True(result.ExitCode == 0, "Oracle native TCPS setup failed: " + result.Stdout + "\n" + result.Stderr);
        foreach (var wallet in new[] { "trusted", "wrong" })
        {
            var directory = Path.Combine(_directory, wallet);
            Directory.CreateDirectory(directory);
            var bytes = await _container.ReadFileAsync("/tmp/hsql-tcps/" + wallet + "/cwallet.sso", ct);
            await File.WriteAllBytesAsync(Path.Combine(directory, "cwallet.sso"), bytes, ct);
        }
    }

    internal OracleConnection CreateConnection(bool wrongHost = false, bool wrongCa = false)
    {
        var container = _container ?? throw new InvalidOperationException("Oracle TLS fixture was not initialized.");
        var model = new BuildDbConnectionModelBase
        {
            Host = wrongHost ? "127.0.0.1" : "localhost",
            Port = container.GetMappedPublicPort(2484).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Username = Username,
            Password = Password,
            Database = Service,
            ExtraSettings = """{"OracleTls":"Tcps"}"""
        };
        var provider = new OracleProvider();
        var settings = new OracleConnectionStringBuilder(provider.BuildConnectionString(model))
        {
            Pooling = false,
            ConnectionTimeout = 10
        };
        var connection = (OracleConnection)provider.CreateConnection(settings.ConnectionString);
        connection.WalletLocation = Path.Combine(_directory, wrongCa ? "wrong" : "trusted");
        return connection;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_container is not null) await _container.DisposeAsync();
        }
        finally
        {
            if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        }
    }
}

// Oracle images are resource-heavy. Do not start this additional full image
// concurrently with existing Oracle strategy fixtures in the same test run.
[CollectionDefinition("Oracle TCPS", DisableParallelization = true)]
public sealed class OracleTcpsCollection { }

[Collection("Oracle TCPS")]
public sealed class OracleTcpsLiveTests(OracleTcpsFixture fixture) : IClassFixture<OracleTcpsFixture>
{
    [Fact]
    public async Task Tcps_TrustedWalletNegotiatesSecureTransport()
    {
        await AssertTcpsAsync();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Tcps_RejectsWrongTrustOrServerName(bool wrongHost, bool wrongCa)
    {
        var ct = TestContext.Current.CancellationToken;
        await AssertTcpsAsync();
        await using var connection = fixture.CreateConnection(wrongHost, wrongCa);
        var error = await Assert.ThrowsAsync<OracleException>(() => connection.OpenAsync(ct));
        // ODP.NET wraps the native SSL diagnostic under ORA-50201.
        // ORA-00542 alone is not certificate evidence: require the underlying
        // SslStream certificate rejection as well, and distinguish DN failure.
        var expectedCode = wrongHost ? "ORA-29003:" : "ORA-00542:";
        Assert.True(error.ToString().Contains(expectedCode, StringComparison.Ordinal), error.ToString());
        if (wrongCa)
            Assert.DoesNotContain("ORA-29003:", error.ToString(), StringComparison.Ordinal);
        Assert.True(HasCertificateRejection(error), error.ToString());
        Assert.Equal(System.Data.ConnectionState.Closed, connection.State);
    }

    private static bool HasCertificateRejection(Exception? error)
    {
        for (; error is not null; error = error.InnerException)
            if (error is AuthenticationException &&
                error.Message.Contains("remote certificate was rejected", StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private async Task AssertTcpsAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateConnection();
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT SYS_CONTEXT('USERENV','NETWORK_PROTOCOL') FROM DUAL";
        Assert.Equal("tcps", (await command.ExecuteScalarAsync(ct))?.ToString(), ignoreCase: true);
    }
}
