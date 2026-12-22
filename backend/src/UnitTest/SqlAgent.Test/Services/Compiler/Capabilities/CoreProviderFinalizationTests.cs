using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public class CoreProviderFinalizationTests
{
    [Fact]
    public void SubQueryAlias_IsVisibleThroughBaseSelectConditionContract()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT (SELECT COUNT(id) FROM orders) AS order_count FROM users",
            SqlAgentToolType.Postgres);
        var query = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var condition = Assert.Single(query.Head.Projection);
        Assert.True(condition.Expression.Unwrapped.IsScalarSubquery);
        Assert.Equal("order_count", condition.Alias.Value.Value);
    }

    [Fact]
    public void ScalarSubqueryProjection_EmitsOuterAlias()
    {
        const string sql = "SELECT (SELECT COUNT(id) FROM orders WHERE user_id = u.id) AS order_count FROM users u";

        var command = Compile(sql, SqlAgentToolType.Postgres);

        Assert.Contains("AS \"order_count\"", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Postgres_UnquotedIdentifiersFoldToLowercaseBeforeQuoting()
    {
        const string sql = "SELECT u.Name FROM users u";

        var command = Compile(sql, SqlAgentToolType.Postgres);

        Assert.Contains("\"u\".\"name\"", command.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"u\".\"Name\"", command.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Firebird_NumericLiteralOnlyExpressionsHaveExplicitParameterTypes()
    {
        const string sql = "SELECT ROUND(1.25, 2) FROM orders";

        var command = Compile(sql, SqlAgentToolType.Firebird);

        Assert.Contains("CAST(@p0 AS DECIMAL", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CAST(@p1 AS INTEGER)", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<decimal>(command.Parameters[0].Value);
        Assert.IsType<int>(command.Parameters[1].Value);
    }

    private static CompiledSqlCommand Compile(string sql, SqlAgentToolType provider) =>
        SqlCoreFacade.CompileQuery(
            SqlDocument.ParseQuery(sql, provider),
            provider,
            new SqlPlanValidationContext("provider-finalization-test"),
            new SqlExecutionPlanPolicy());
}
