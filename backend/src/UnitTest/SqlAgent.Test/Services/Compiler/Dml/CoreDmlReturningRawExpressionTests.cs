using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreDmlReturningRawExpressionTests
{
    [Fact]
    public void Parse_PostgresRawReturningExpression_ProducesCanonicalExpressionItem()
    {
        var parsed = SqlDocument.ParseDml(
            "DELETE FROM users WHERE id = 1 RETURNING id + id AS doubled_id",
            SqlAgentToolType.Postgres);

        var delete = Assert.IsType<S.Statement.DeleteStatement>(parsed.Syntax).Item;
        var item = Assert.IsType<S.ReturningItem.ReturningExpression>(Assert.Single(delete.Returning));
        Assert.IsType<S.Expr.Binary>(item.Expression.Unwrapped);
        Assert.Equal("doubled_id", item.Item2?.Value.Value);
    }

    [Fact]
    public void Compile_PostgresRawReturningExpression_LowersBindingFreeExpression()
    {
        var parsed = SqlDocument.ParseDml(
            "DELETE FROM users WHERE id = 1 RETURNING id + id AS doubled_id",
            SqlAgentToolType.Postgres);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"));

        Assert.True(command.ReturnsRows);
        Assert.Contains("doubled_id", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Single(command.Parameters);
        Assert.Equal(1, command.Parameters[0].Value);
    }

    [Fact]
    public void Compile_PostgresRawReturningLiteralExpression_ParameterizesInsideNativeDmlFragment()
    {
        var parsed = SqlDocument.ParseDml(
            "DELETE FROM users WHERE id = 1 RETURNING id + 2",
            SqlAgentToolType.Postgres);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"));

        Assert.True(command.ReturnsRows);
        Assert.DoesNotContain(" + 2", command.Sql, StringComparison.Ordinal);
        Assert.Equal(new object?[] { 1, 2 }, command.Parameters.Select(x => x.Value).ToArray());
    }

    [Fact]
    public void ParseAndCompile_Sqlite335RawReturningExpression_UsesCanonicalExpressionItem()
    {
        var profile = new SqlProviderCapabilityProfile(
            SqlAgentToolType.Sqlite,
            ServerVersion: new Version(3, 35));

        var parsed = SqlDocument.ParseDml(
            "DELETE FROM users WHERE id = 1 RETURNING id + id AS doubled_id",
            SqlAgentToolType.Sqlite,
            profile);

        var delete = Assert.IsType<S.Statement.DeleteStatement>(parsed.Syntax).Item;
        var item = Assert.IsType<S.ReturningItem.ReturningExpression>(Assert.Single(delete.Returning));
        Assert.IsType<S.Expr.Binary>(item.Expression.Unwrapped);
        Assert.Equal("doubled_id", item.Item2?.Value.Value);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Sqlite,
            new SqlPlanValidationContext("sqlite-rich-returning-raw-v1"),
            targetProfile: profile, policy: null, conflictTargetAssurance: null);

        Assert.True(command.ReturnsRows);
        Assert.Contains("RETURNING", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("doubled_id", command.Sql, StringComparison.OrdinalIgnoreCase);
    }
}
