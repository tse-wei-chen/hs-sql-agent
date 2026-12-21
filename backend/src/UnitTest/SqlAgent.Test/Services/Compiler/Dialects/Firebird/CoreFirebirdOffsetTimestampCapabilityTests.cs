using HsSqlCore.Compiler;
using System.Collections.Immutable;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreFirebirdOffsetTimestampCapabilityTests
{
    private const string Timestamp = "TIMESTAMP WITH TIME ZONE '2026-08-27 17:30:00+08:00'";

    [Fact]
    public void Matrix_MySqlOffsetTimestamp_RemainsRejected()
    {
        var capability = OffsetCapability(
            SqlCapabilityMatrix.ForProvider(SqlAgentToolType.MySQL));

        Assert.Equal(SqlCapabilityStatus.Rejected, capability.Status);
        Assert.Contains(
            "UTC offset",
            capability.Detail,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompileQuery_MySqlOffsetTimestamp_UsesCanonicalCapabilityId()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileQuery(
                OffsetQuery(),
                SqlAgentToolType.MySQL,
                new SqlPlanValidationContext("mysql-offset-v1"),
                new SqlExecutionPlanPolicy()));

        Assert.Contains(
            "temporal.offset_timestamp",
            error.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "literal.timestamp_offset",
            error.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Matrix_FirebirdOffsetTimestamp_RequiresVersion4Profile()
    {
        Assert.Equal(
            SqlCapabilityStatus.Rejected,
            OffsetCapability(SqlCapabilityMatrix.ForProvider(SqlAgentToolType.Firebird)).Status);
        Assert.Equal(
            SqlCapabilityStatus.Rejected,
            OffsetCapability(SqlCapabilityMatrix.ForProvider(
                SqlAgentToolType.Firebird,
                FirebirdProfile(3))).Status);

        var supported = OffsetCapability(SqlCapabilityMatrix.ForProvider(
            SqlAgentToolType.Firebird,
            FirebirdProfile(4)));
        Assert.Equal(SqlCapabilityStatus.Translated, supported.Status);
        Assert.Contains("4.0+", supported.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public void CompileQuery_FirebirdOffsetTimestamp_FailsClosedWithoutVersion4(
        int? majorVersion)
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileQuery(
                OffsetQuery(),
                SqlAgentToolType.Firebird,
                new SqlPlanValidationContext("firebird-offset-v1"),
                new SqlExecutionPlanPolicy(),
                majorVersion is null ? null : FirebirdProfile(majorVersion.Value)));

        Assert.Contains("temporal.offset_timestamp", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("4.0", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompileQuery_Firebird4OffsetTimestamp_UsesTimestampWithTimeZone()
    {
        var command = SqlCoreFacade.CompileQuery(
            OffsetQuery(),
            SqlAgentToolType.Firebird,
            new SqlPlanValidationContext("firebird-offset-v1"),
            new SqlExecutionPlanPolicy(),
            FirebirdProfile(4));

        Assert.Contains("TIMESTAMP WITH TIME ZONE", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Single(command.Parameters);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public void CompileInsert_FirebirdOffsetTimestamp_FailsClosedWithoutVersion4(
        int? majorVersion)
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                OffsetInsert(),
                SqlAgentToolType.Firebird,
                new SqlPlanValidationContext("firebird-offset-v1"),
                policy: new DmlCompilationPolicy(),
                targetProfile: majorVersion is null ? null : FirebirdProfile(majorVersion.Value), conflictTargetAssurance: null));

        Assert.Contains("temporal.offset_timestamp", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("4.0", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompileInsert_Firebird4OffsetTimestamp_UsesTimestampWithTimeZone()
    {
        var command = SqlCoreFacade.CompileDml(
            OffsetInsert(),
            SqlAgentToolType.Firebird,
            new SqlPlanValidationContext("firebird-offset-v1"),
            policy: new DmlCompilationPolicy(),
            targetProfile: FirebirdProfile(4), conflictTargetAssurance: null);

        Assert.Contains("TIMESTAMP WITH TIME ZONE", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Single(command.Parameters);
    }

    private static SqlCapability OffsetCapability(ProviderSqlCapabilities matrix) =>
        Assert.Single(matrix.Capabilities, item => item.Id == "temporal.offset_timestamp");

    private static SqlDocument OffsetQuery()
    {
        return SqlDocument.ParseQuery($"SELECT {Timestamp} AS event_time FROM events", SqlAgentToolType.Postgres);
    }

    private static SqlDocument OffsetInsert() =>
        SqlDocument.ParseDml($"INSERT INTO events (event_time) VALUES ({Timestamp})", SqlAgentToolType.Postgres);

    private static SqlProviderCapabilityProfile FirebirdProfile(int majorVersion) =>
        new(
            SqlAgentToolType.Firebird,
            ServerVersion: new Version(majorVersion, 0));
}
