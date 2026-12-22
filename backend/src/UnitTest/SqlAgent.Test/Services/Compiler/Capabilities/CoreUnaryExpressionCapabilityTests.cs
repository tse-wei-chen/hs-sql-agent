using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreUnaryExpressionCapabilityTests
{
    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.MsSqlServer)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void Parse_UnaryMinusColumn_IsStructured(SqlAgentToolType provider)
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT -amount FROM orders",
            provider);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var unary = Assert.IsType<S.Expr.Unary>(
            Assert.Single(select.Head.Projection).Expression.Unwrapped);

        Assert.Equal(S.UnaryOperator.Negate, unary.Item1);
        Assert.IsType<S.Expr.Column>(unary.Item2.Unwrapped);
    }

    [Fact]
    public void Parse_UnaryPlusArithmeticExpression_IsStructured()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT +(amount * 2) FROM orders",
            SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var unary = Assert.IsType<S.Expr.Unary>(
            Assert.Single(select.Head.Projection).Expression.Unwrapped);

        Assert.Equal(S.UnaryOperator.Positive, unary.Item1);
        Assert.IsType<S.Expr.Binary>(unary.Item2.Unwrapped);
    }

    [Fact]
    public void Compile_UnaryMinusColumn_PreservesNegation()
    {
        var command = Compile(
            "SELECT -amount FROM orders",
            SqlAgentToolType.Postgres,
            SqlAgentToolType.Postgres);

        Assert.Contains("-", command.Sql, StringComparison.Ordinal);
        Assert.Contains("amount", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_UnaryPlus_IsNormalizedAsIdentity()
    {
        var command = Compile(
            "SELECT +(amount * 2) FROM orders",
            SqlAgentToolType.Postgres,
            SqlAgentToolType.Postgres);

        Assert.Contains("*", command.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("(+", command.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_UnaryMinusAcrossProviders_RemainsStructuredArithmetic()
    {
        var command = Compile(
            "SELECT -amount FROM orders",
            SqlAgentToolType.Postgres,
            SqlAgentToolType.Oracle);

        Assert.Contains("-", command.Sql, StringComparison.Ordinal);
        Assert.Contains("AMOUNT", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_SignedNumericLiteral_PreservesExistingLiteralShape()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT -12.5",
            SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        Assert.IsType<S.Expr.Literal>(Assert.Single(select.Head.Projection).Expression.Unwrapped);
    }

    [Fact]
    public void Matrix_TracksUnaryNumericCapability()
    {
        foreach (var provider in Enum.GetValues<SqlAgentToolType>())
        {
            var capability = Assert.Single(
                SqlCapabilityMatrix.ForProvider(provider).Capabilities,
                item => item.Id == "expression.unary_numeric");

            Assert.Equal(SqlCapabilityStatus.Translated, capability.Status);
        }
    }

    private static CompiledSqlCommand Compile(
        string sql,
        SqlAgentToolType source,
        SqlAgentToolType target)
    {
        var parsed = SqlDocument.ParseQuery(sql, source);
        return SqlCoreFacade.CompileQuery(
            parsed,
            target,
            new SqlPlanValidationContext("unary-expression-v1"),
            new SqlExecutionPlanPolicy());
    }
}
