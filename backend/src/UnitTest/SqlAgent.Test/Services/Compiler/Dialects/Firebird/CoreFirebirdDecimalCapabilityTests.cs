using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreFirebirdDecimalCapabilityTests
{
    [Fact]
    public void Matrix_FirebirdExtendedDecimal_RequiresVersion4Profile()
    {
        Assert.Equal(
            SqlCapabilityStatus.Rejected,
            ExtendedDecimalCapability(
                SqlCapabilityMatrix.ForProvider(SqlAgentToolType.Firebird)).Status);
        Assert.Equal(
            SqlCapabilityStatus.Rejected,
            ExtendedDecimalCapability(
                SqlCapabilityMatrix.ForProvider(
                    SqlAgentToolType.Firebird,
                    FirebirdProfile(3))).Status);

        var supported = ExtendedDecimalCapability(
            SqlCapabilityMatrix.ForProvider(
                SqlAgentToolType.Firebird,
                FirebirdProfile(4)));
        Assert.Equal(SqlCapabilityStatus.Translated, supported.Status);
        Assert.Contains("4.0+", supported.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompileQuery_FirebirdLegacyPrecisionDecimal_PreservesFullScaleWithoutProfile()
    {
        const decimal value = 0.123456789012345678m;

        var command = CompileQuery(value, targetProfile: null);

        Assert.Contains("DECIMAL(18,18)", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DECIMAL(38,10)", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Single(command.Parameters);
        Assert.Equal(value, Assert.IsType<decimal>(command.Parameters[0].Value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(3)]
    public void CompileQuery_FirebirdExtendedPrecisionDecimal_FailsClosedWithoutVersion4(
        int? majorVersion)
    {
        const decimal value = 1234567890123456789.1m;

        var error = Assert.Throws<SqlCompilationException>(() =>
            CompileQuery(
                value,
                majorVersion is null ? null : FirebirdProfile(majorVersion.Value)));

        Assert.Contains("numeric.decimal_extended", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("4.0", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DECIMAL(20,1)", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompileQuery_Firebird4ExtendedPrecisionDecimal_UsesExactShape()
    {
        const decimal value = 1234567890123456789.1m;

        var command = CompileQuery(value, FirebirdProfile(4));

        Assert.Contains("DECIMAL(20,1)", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Single(command.Parameters);
        Assert.Equal(value, Assert.IsType<decimal>(command.Parameters[0].Value));
    }

    [Fact]
    public void CompileInsert_Firebird4ExtendedPrecisionDecimal_UsesSameTargetContract()
    {
        const decimal value = 1234567890123456789.1m;

        var command = SqlCoreFacade.CompileDml(
            DecimalInsert(value),
            SqlAgentToolType.Firebird,
            new SqlPlanValidationContext("firebird-decimal-v1"),
            policy: new DmlCompilationPolicy(),
            targetProfile: FirebirdProfile(4), conflictTargetAssurance: null);

        Assert.Contains("DECIMAL(20,1)", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Single(command.Parameters);
        Assert.Equal(value, Assert.IsType<decimal>(command.Parameters[0].Value));
    }

    private static CompiledSqlCommand CompileQuery(
        decimal value,
        SqlProviderCapabilityProfile? targetProfile) =>
        SqlCoreFacade.CompileQuery(
            DecimalQuery(value),
            SqlAgentToolType.Firebird,
            new SqlPlanValidationContext("firebird-decimal-v1"),
            new SqlExecutionPlanPolicy(),
            targetProfile);

    private static SqlDocument DecimalQuery(decimal value)
    {
        return SqlDocument.ParseQuery(
            FormattableString.Invariant($"SELECT {value} AS amount FROM orders"), SqlAgentToolType.Postgres);
    }

    private static SqlDocument DecimalInsert(decimal value) =>
        SqlDocument.ParseDml(
            FormattableString.Invariant($"INSERT INTO orders (amount) VALUES ({value})"), SqlAgentToolType.Postgres);

    private static SqlCapability ExtendedDecimalCapability(ProviderSqlCapabilities matrix) =>
        Assert.Single(
            matrix.Capabilities,
            item => item.Id == "numeric.decimal_extended");

    private static SqlProviderCapabilityProfile FirebirdProfile(int majorVersion) =>
        new(
            SqlAgentToolType.Firebird,
            new Version(majorVersion, 0));
}
