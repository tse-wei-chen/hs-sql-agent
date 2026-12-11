using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using HsSqlAgent.SqlCore.Models;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace SqlAgent.Test.Providers;

// A single TLS-enabled PostgreSQL container serves all trust cases. Certificates
// are generated for this fixture only; no private key or trust-store changes
// are committed, and no certificate validation callback is installed.
public sealed class PostgresVerifiedTlsFixture : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hsql-pg-tls-" + Guid.NewGuid().ToString("N"));
    private PostgreSqlContainer? _container;
    private const string Database = "tls_contract";
    private const string Username = "tls_user";
    private const string Password = "fixture-only";

    private string TrustedRoot => Path.Combine(_directory, "root.pem");
    private string WrongRoot => Path.Combine(_directory, "wrong-root.pem");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_directory);
        using var rootKey = RSA.Create(2048);
        using var wrongKey = RSA.Create(2048);
        using var serverKey = RSA.Create(2048);
        using var root = CreateRoot(rootKey, "HsSqlAgent fixture CA");
        using var wrongRoot = CreateRoot(wrongKey, "HsSqlAgent unrelated CA");
        var request = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var server = request.Create(root, DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddHours(2), RandomNumberGenerator.GetBytes(16));

        var certificate = Path.Combine(_directory, "server.pem");
        var key = Path.Combine(_directory, "server.key");
        File.WriteAllText(TrustedRoot, root.ExportCertificatePem());
        File.WriteAllText(WrongRoot, wrongRoot.ExportCertificatePem());
        File.WriteAllText(certificate, server.ExportCertificatePem());
        File.WriteAllText(key, serverKey.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(key, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        _container = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase(Database)
            .WithUsername(Username)
            .WithPassword(Password)
            .WithSsl(certificate, key, TrustedRoot)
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
            RootCertificate = wrongRoot ? WrongRoot : TrustedRoot,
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
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static X509Certificate2 CreateRoot(RSA key, string name)
    {
        var request = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1));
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
        Assert.Equal(true, Assert.IsType<bool>(await command.ExecuteScalarAsync(ct)));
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
