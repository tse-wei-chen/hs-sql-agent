using HsSqlAgent.Provider.Abstractions;
using HsSqlCore.Compiler.Models;
using MySql.Data.MySqlClient;
using Npgsql;
using Xunit;

namespace SqlAgent.Test.Providers;

public sealed class VerifiedTlsSettingsTests
{
    [Theory]
    [InlineData("""{"SslMode":"VerifyFull"}""", true)]
    [InlineData("""{"SslMode":"DriverDefault"}""", false)]
    [InlineData("""{"Encrypt":false,"TrustServerCertificate":true}""", false)]
    [InlineData(null, false)]
    public void StructuredProviders_ApplyExplicitVerifiedModeWithoutReinterpretingLegacyOptions(string? settings, bool verified)
    {
        var model = new BuildDbConnectionModelBase { Host = "db.example.test", ExtraSettings = settings };
        var postgres = new NpgsqlConnectionStringBuilder(new PostgresProvider().BuildConnectionString(model));
        var mysql = new MySqlConnectionStringBuilder(new MySqlProvider().BuildConnectionString(model));

        Assert.Equal(verified ? SslMode.VerifyFull : new NpgsqlConnectionStringBuilder().SslMode, postgres.SslMode);
#if NET10_0_OR_GREATER
        if (verified) Assert.Equal(GssEncryptionMode.Disable, postgres.GssEncryptionMode);
#endif
        Assert.Equal(verified ? MySqlSslMode.VerifyFull : new MySqlConnectionStringBuilder().SslMode, mysql.SslMode);
    }

    [Fact]
    public void Postgres_VerifyFullRejectsUnixSocketInsteadOfBypassingTls()
    {
        var model = new BuildDbConnectionModelBase { Host = "/var/run/postgresql", ExtraSettings = """{"SslMode":"VerifyFull"}""" };
        Assert.Throws<ArgumentException>(() => new PostgresProvider().BuildConnectionString(model));
    }

    [Theory]
    [InlineData("""{"SslMode":"Require"}""")]
    [InlineData("""{"SslMode":"VerifyFull","SslMode":"DriverDefault"}""")]
    public void StructuredProviders_RejectUnsupportedOrAmbiguousTlsSettings(string settings)
    {
        var model = new BuildDbConnectionModelBase { Host = "db.example.test", ExtraSettings = settings };
        Assert.Throws<ArgumentException>(() => new PostgresProvider().BuildConnectionString(model));
        Assert.Throws<ArgumentException>(() => new MySqlProvider().BuildConnectionString(model));
    }
}
