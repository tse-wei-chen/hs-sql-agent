using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public class CoreAggregateLocalOrderingModelTests
{
    [Fact]
    public void QueryCompiler_ModeledAggregateLocalOrdering_FailsClosedBeforeLowering()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT STRING_AGG(name, ',' ORDER BY name) FROM users",
            SqlAgentToolType.Postgres);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileQuery(
                parsed,
                SqlAgentToolType.Firebird,
                new SqlPlanValidationContext("policy-v1"),
                new SqlExecutionPlanPolicy()));

        Assert.Contains("aggregate-local ORDER BY", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QueryCompiler_ModeledAggregateLocalOrderingInsideScalarSubquery_FailsClosed()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT (SELECT STRING_AGG(name, ',' ORDER BY name) FROM audit_log) FROM users",
            SqlAgentToolType.Postgres);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileQuery(
                parsed,
                SqlAgentToolType.Firebird,
                new SqlPlanValidationContext("policy-v1"),
                new SqlExecutionPlanPolicy()));

        Assert.Contains("aggregate-local ORDER BY", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QueryCompiler_StructuredSqlServerConstantOrdering_RemainsFailClosed()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT STRING_AGG(name, ',' ORDER BY 1) FROM users",
            SqlAgentToolType.Postgres);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileQuery(
                parsed,
                SqlAgentToolType.MsSqlServer,
                new SqlPlanValidationContext("policy-v1"),
                new SqlExecutionPlanPolicy(),
                new SqlProviderCapabilityProfile(
                    SqlAgentToolType.MsSqlServer,
                    new Version(14, 0),
                    110)));

        Assert.Contains("non-constant", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("column", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DmlCompiler_ModeledAggregateLocalOrdering_FailsClosedBeforeLowering()
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE users SET summary = STRING_AGG(name, ',' ORDER BY name DESC) WHERE id = 1",
            SqlAgentToolType.Postgres);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed,
                SqlAgentToolType.Firebird,
                new SqlPlanValidationContext("policy-v1")));

        Assert.Contains("aggregate-local ORDER BY", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
