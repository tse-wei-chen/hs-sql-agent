using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public class CoreCompilerBoundaryTests
{
    [Fact]
    public void Compile_PreservesParsedPredicate()
    {
        const string sql = "SELECT id FROM users WHERE deleted_at IS NULL";

        var parsed = SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres);
        var syntax = parsed.Syntax;
        var command = SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());

        Assert.Equal(sql, parsed.SourceText);
        Assert.Same(syntax, parsed.Syntax);
        Assert.Contains("IS NULL", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_SqlDocument_IsTheTypedCompilerEntryPoint()
    {
        const string sql = "SELECT id FROM users";
        var parsed = SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres);

        var command = SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext(
                "policy-v1",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "users" }),
            new SqlExecutionPlanPolicy(10));

        Assert.Contains("users", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(command.PlanFingerprint));
    }
}
