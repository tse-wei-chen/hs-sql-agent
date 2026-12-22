using HsSqlCore.Compiler;
using HsSqlCore.Compiler.Core.Compilation;
using HsSqlCore.Compiler.Core.Pipeline;
using HsSqlCore.Compiler.Enums;
using Xunit;

namespace SqlAgent.Test.Services;

/// <summary>
/// Regression contracts for the domain-specific policy/typestate split.
/// All source providers must retain their existing native renderer and safety behavior.
/// </summary>
public sealed class SqlCoreSeparatedPipelineTests
{
    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.MsSqlServer)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void QueryPipeline_StillProducesANativeQueryCommand(SqlAgentToolType provider)
    {
        var command = SqlCoreFacade.CompileQuery("SELECT id FROM users WHERE id = 1", provider, provider, new SqlPlanValidationContext("separated-pipeline-v1"), new SqlExecutionPlanPolicy(5), TestContext.Current.CancellationToken);

        Assert.Equal(SqlStatementKind.Query, command.Kind);
        Assert.Contains("SELECT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.NotEmpty(command.PlanFingerprint);
        Assert.NotNull(command.CompileEvidence);
        Assert.Contains(command.Parameters, p => Equals(p.Value, 1));
    }

    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.MsSqlServer)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void MutationPipeline_StillProducesAParameterizedCommand(SqlAgentToolType provider)
    {
        var command = SqlCoreFacade.CompileDml("UPDATE users SET name = 'Ada' WHERE id = 1", provider, provider, new SqlPlanValidationContext("separated-pipeline-v1"), TestContext.Current.CancellationToken);

        Assert.Equal(SqlStatementKind.Update, command.Kind);
        Assert.Contains("UPDATE", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("'Ada'", command.Sql, StringComparison.Ordinal);
        Assert.Contains(command.Parameters, p => Equals(p.Value, "Ada"));
        Assert.Contains(command.Parameters, p => Equals(p.Value, 1));
    }

    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.MsSqlServer)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void MutationPipeline_StillDeniesUnboundedUpdate(SqlAgentToolType provider)
    {
        var denied = Assert.Throws<UnauthorizedAccessException>(() =>
            SqlCoreFacade.CompileDml("UPDATE users SET name = 'Ada'", provider, provider, new SqlPlanValidationContext("separated-pipeline-v1"), TestContext.Current.CancellationToken));

        Assert.Contains("WHERE", denied.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MutationPipeline_ExplicitFullTablePermissionRemainsEffective()
    {
        var command = SqlCoreFacade.CompileDml(
            HsSqlCore.Compiler.SqlParsing.SqlDocument.ParseDml(
                "UPDATE users SET name = 'Ada'",
                SqlAgentToolType.Postgres),
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("separated-pipeline-full-table-v1"),
            policy: new DmlCompilationPolicy(false, true, true, false), targetProfile: null, conflictTargetAssurance: null);

        Assert.Equal(SqlStatementKind.Update, command.Kind);
    }

    [Fact]
    public void QueryPipeline_RejectsMutationAtPublicApiBoundary()
    {
        Assert.ThrowsAny<Exception>(() =>
            SqlCoreFacade.CompileQuery("UPDATE users SET name = 'Ada' WHERE id = 1", SqlAgentToolType.Postgres, SqlAgentToolType.Postgres, new SqlPlanValidationContext("separated-pipeline-api-v1"), new SqlExecutionPlanPolicy(5), TestContext.Current.CancellationToken));
    }
}
