using System.Data;
using System.Data.Common;
using HsSqlAgent.Provider.Abstractions;
using Moq;
using SqlAgent.Service.Core.Execution;
using Xunit;

namespace SqlAgent.Test.Providers;

public sealed class ProviderServerVersionTests
{
    [Fact]
    public void Capture_PreservesReportedIdentityAndParsesVersion()
    {
        var connection = Connection(ConnectionState.Open, "  PostgreSQL 15.4 (distribution)  ");
        var profile = RuntimeServerProfileVerifier.Capture(SqlAgentToolType.Postgres, connection.Object);

        Assert.Equal("PostgreSQL 15.4 (distribution)", profile.ServerVersionIdentity);
        Assert.Equal(new Version(15, 4), profile.TargetProfile.ServerVersion);
        Assert.Equal(profile.ServerVersionIdentity, ProviderServerVersion.ReadIdentity(connection.Object));
    }

    [Theory]
    [InlineData("")]
    [InlineData("unknown")]
    public void Capture_UnrecognizedVersionRemainsUnknown(string reportedVersion)
    {
        var connection = Connection(ConnectionState.Open, reportedVersion);
        var profile = RuntimeServerProfileVerifier.Capture(SqlAgentToolType.Postgres, connection.Object);

        Assert.Equal(reportedVersion, profile.ServerVersionIdentity);
        Assert.Null(profile.TargetProfile.ServerVersion);
        Assert.Null(ProviderServerVersion.Parse(reportedVersion));
    }

    [Fact]
    public void ReadIdentity_RejectsClosedConnectionWithoutReadingVersion()
    {
        var connection = Connection(ConnectionState.Closed, "15.4");

        Assert.Throws<InvalidOperationException>(() => ProviderServerVersion.ReadIdentity(connection.Object));
        connection.VerifyGet(c => c.ServerVersion, Times.Never);
    }

    [Fact]
    public void EnsureMatches_RejectsChangedIdentityEvenWhenParsedVersionMatches()
    {
        var connection = Connection(ConnectionState.Open, "15.4 distribution-b");

        RuntimeServerProfileVerifier.EnsureMatches(connection.Object, "15.4 distribution-b");
        Assert.Throws<InvalidOperationException>(() =>
            RuntimeServerProfileVerifier.EnsureMatches(connection.Object, "15.4 distribution-a"));
    }

    private static Mock<DbConnection> Connection(ConnectionState state, string version)
    {
        var connection = new Mock<DbConnection>();
        connection.SetupGet(c => c.State).Returns(state);
        connection.SetupGet(c => c.ServerVersion).Returns(version);
        return connection;
    }
}
