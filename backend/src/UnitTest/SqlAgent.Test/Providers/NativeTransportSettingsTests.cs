using HsSqlAgent.Provider.Abstractions;
using FirebirdSql.Data.FirebirdClient;
using HsSqlCore.Compiler.Models;
using Oracle.ManagedDataAccess.Client;
using Xunit;

namespace SqlAgent.Test.Providers;

public sealed class NativeTransportSettingsTests
{
    [Theory]
    [InlineData("""{"OracleTls":"Tcps"}""", true)]
    [InlineData("""{"OracleTls":"DriverDefault"}""", false)]
    [InlineData(null, false)]
    public void Oracle_UsesExplicitTcpsAndDnMatchingOrPreservesLegacy(string? settings, bool tcps)
    {
        var model = new BuildDbConnectionModelBase { Host = "db.example.test", Port = "2484", Database = "app.example.test", Username = "test_user", Password = "fixture-only", ExtraSettings = settings };
        var source = new OracleConnectionStringBuilder(new OracleProvider().BuildConnectionString(model)).DataSource;
        Assert.Equal(tcps
            ? "(DESCRIPTION=(ADDRESS=(PROTOCOL=TCPS)(HOST=db.example.test)(PORT=2484))(CONNECT_DATA=(SERVICE_NAME=app.example.test))(SECURITY=(SSL_SERVER_DN_MATCH=YES)))"
            : "db.example.test:2484/app.example.test", source);
    }

    [Theory]
    [InlineData("db)(PROTOCOL=TCP", "2484", "app")]
    [InlineData("db.example.test", "2484)(HOST=other", "app")]
    [InlineData("db.example.test", "2484", "app?ssl_server_dn_match=no")]
    [InlineData("db.example.test", "65536", "app")]
    public void Oracle_TcpsRejectsDescriptorInjectionAndInvalidPort(string host, string port, string database)
    {
        var model = new BuildDbConnectionModelBase { Host = host, Port = port, Database = database, Username = "test_user", Password = "fixture-only", ExtraSettings = """{"OracleTls":"Tcps"}""" };
        Assert.Throws<ArgumentException>(() => new OracleProvider().BuildConnectionString(model));
    }

    [Theory]
    [InlineData("""{"WireCrypt":"Required"}""", true)]
    [InlineData("""{"WireCrypt":"DriverDefault"}""", false)]
    [InlineData("""{"Encrypt":false,"TrustServerCertificate":true}""", false)]
    [InlineData(null, false)]
    public void Firebird_UsesNativeRequiredOrPreservesLegacy(string? settings, bool required)
    {
        var model = new BuildDbConnectionModelBase { Host = "db.example.test", Database = "app", Username = "test_user", Password = "fixture-only", ExtraSettings = settings };
        var result = new FbConnectionStringBuilder(new FirebirdProvider().BuildConnectionString(model));
        Assert.Equal(required ? FbWireCrypt.Required : new FbConnectionStringBuilder().WireCrypt, result.WireCrypt);
    }

    [Theory]
    [InlineData("""{"OracleTls":"Tcps","OracleTls":"DriverDefault"}""")]
    [InlineData("""{"WireCrypt":"Disabled"}""")]
    public void NativeProviders_RejectAmbiguousOrUnsupportedSettings(string settings)
    {
        var model = new BuildDbConnectionModelBase { Host = "db.example.test", Database = "app", Username = "test_user", Password = "fixture-only", ExtraSettings = settings };
        Assert.Throws<ArgumentException>(() => new OracleProvider().BuildConnectionString(model));
        Assert.Throws<ArgumentException>(() => new FirebirdProvider().BuildConnectionString(model));
    }
}
