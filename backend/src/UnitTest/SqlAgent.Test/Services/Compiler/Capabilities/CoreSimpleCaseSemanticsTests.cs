using HsSqlCore.Compiler;
using System.Collections.Immutable;
using Xunit;

namespace SqlAgent.Test.Services;

public class CoreSimpleCaseSemanticsTests
{
    [Fact]
    public void Parse_SimpleCaseWithFunctionOperand_UsesFirstClassNode()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT CASE ABS(id) WHEN 1 THEN 'one' ELSE 'other' END FROM users",
            SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        var simple = Assert.IsType<S.Expr.SimpleCase>(Assert.Single(select.Head.Projection).Expression.Unwrapped);
        Assert.True(simple.Item1.Unwrapped.IsFunctionCall);
        Assert.True(Assert.Single(simple.Item2.Items).Match.Unwrapped.IsLiteral);
    }

    [Fact]
    public void Compile_SimpleCaseFunctionOperand_IsEmittedOnce()
    {
        var command = CompileQuery(
            "SELECT CASE ABS(id) WHEN 1 THEN 'one' WHEN 2 THEN 'two' ELSE 'other' END FROM users");

        // With a table allowlist, PostgreSQL Query policy pins built-ins to
        // pg_catalog so search_path cannot shadow an otherwise-safe ABS call.
        Assert.Contains("CASE PG_CATALOG.ABS(", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, CountOccurrences(command.Sql, "ABS(", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("ABS(\"id\") =", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_SimpleCaseScalarSubqueryOperand_IsEmittedOnce()
    {
        var command = CompileQuery(
            "SELECT CASE (SELECT MAX(value) FROM config) " +
            "WHEN 1 THEN 'one' WHEN 2 THEN 'two' ELSE 'other' END FROM users",
            "users",
            "config");

        Assert.Contains("CASE (SELECT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, CountOccurrences(command.Sql, "\"config\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Compile_DmlSimpleCaseFunctionOperand_IsEmittedOnce()
    {
        var command = SqlCoreFacade.CompileDml(
            SqlDocument.ParseDml(
                "DELETE FROM orders WHERE CASE ABS(id) " +
                "WHEN 1 THEN TRUE WHEN 2 THEN FALSE ELSE FALSE END",
                SqlAgentToolType.Postgres),
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            policy: new DmlCompilationPolicy(), targetProfile: null, conflictTargetAssurance: null);

        Assert.Contains("CASE ABS(", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, CountOccurrences(command.Sql, "ABS(", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Parse_SimpleCaseBranchesShareOneImmutableOperand()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT CASE id WHEN 1 THEN 'one' WHEN 2 THEN 'two' ELSE 'other' END FROM users",
            SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var projection = Assert.Single(select.Head.Projection);
        var simple = Assert.IsType<S.Expr.SimpleCase>(projection.Expression.Unwrapped);
        Assert.True(simple.Item1.Unwrapped.IsColumn);
        Assert.Equal(2, simple.Item2.Items.Length);
        Assert.All(simple.Item2.Items, branch => Assert.True(branch.Match.Unwrapped.IsLiteral));
        Assert.False(typeof(S.Expr.SimpleCase).GetProperty(nameof(simple.Item1))!.CanWrite);
    }

    [Fact]
    public void Parse_SearchedCase_RemainsSearchedCase()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT CASE WHEN id = 1 THEN 'one' ELSE 'other' END FROM users",
            SqlAgentToolType.Postgres);
        var expression = Assert.Single(Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item.Head.Projection).Expression;

        Assert.True(expression.Unwrapped.IsSearchedCase);
        Assert.False(expression.Unwrapped.IsSimpleCase);
    }

    private static CompiledSqlCommand CompileQuery(string sql, params string[] tables) =>
        SqlCoreFacade.CompileQuery(
            SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres),
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext(
                "policy-v1",
                new HashSet<string>(
                    tables.Length == 0 ? new[] { "users" } : tables,
                    StringComparer.OrdinalIgnoreCase)),
            new SqlExecutionPlanPolicy());

    private static int CountOccurrences(string value, string token, StringComparison comparison)
    {
        var count = 0;
        var index = 0;
        while ((index = value.IndexOf(token, index, comparison)) >= 0)
        {
            count++;
            index += token.Length;
        }
        return count;
    }
}
