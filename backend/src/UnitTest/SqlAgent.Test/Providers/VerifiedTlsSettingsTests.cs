using HsSqlAgent.SqlCore.Models;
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
        Assert.Equal(verified ? MySqlSslMode.VerifyFull : new MySqlConnectionStringBuilder().SslMode, mysql.SslMode);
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
