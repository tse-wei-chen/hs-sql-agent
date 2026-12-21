using HsSqlAgent.Provider.Abstractions;
using Microsoft.Data.SqlClient;
using HsSqlCore.Compiler.Models;
using Xunit;

namespace SqlAgent.Test.Providers;

public sealed class SqlServerTransportSettingsTests
{
    [Fact]
    public void BuildConnectionString_DefaultRequiresEncryptionAndCertificateValidation()
    {
        var result = Build(null);

        Assert.Equal(SqlConnectionEncryptOption.Mandatory, result.Encrypt);
        Assert.False(result.TrustServerCertificate);
    }

    [Fact]
    public void BuildConnectionString_ExplicitLegacyOptionsRemainSupported()
    {
        var result = Build("""{"Encrypt":false,"TrustServerCertificate":true}""");

        Assert.Equal(SqlConnectionEncryptOption.Optional, result.Encrypt);
        Assert.True(result.TrustServerCertificate);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"Encrypt":true,"Encrypt":false}""")]
    [InlineData("""{"TrustServerCertificate":"true"}""")]
    public void BuildConnectionString_RejectsMalformedTransportOptions(string extraSettings)
    {
        var error = Assert.Throws<ArgumentException>(() => Build(extraSettings));

        Assert.Equal("ExtraSettings", error.ParamName);
    }

    private static SqlConnectionStringBuilder Build(string? extraSettings) =>
        new(new MsSqlServerProvider().BuildConnectionString(new BuildDbConnectionModelBase
        {
            Host = "db.example.test",
            Database = "app",
            Username = "user",
            Password = "fixture-only",
            ExtraSettings = extraSettings
        }));
}
