using Xunit;

namespace SqlAgent.Test.Services;

public class QuerySyntaxTests
{
    [Fact]
    public void Map_BasicQuery_ProducesCanonicalExpressions()
    {
        const string sql = "SELECT o.id, SUM(o.total) AS total FROM sales.orders o WHERE o.status = 'open' AND o.id IN (1,2,3)";

        var statement = Assert.IsType<S.Statement.QueryStatement>(SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres).Syntax).Item.Head;

        var source = Assert.IsType<S.TableSource.NamedTable>(statement.From.Value);
        Assert.Equal("sales", source.Item1.Parts[0].Value);
        Assert.Equal("orders", source.Item1.Parts[1].Value);
        Assert.Equal("o", source.Item2?.Value.Value);
        Assert.Equal(2, statement.Projection.Length);
        var predicate = Assert.IsType<S.Expr.Binary>(statement.Where.Value.Unwrapped);
        Assert.Equal(S.BinaryOperator.And, predicate.Item1);
        Assert.IsType<S.Expr.InList>(predicate.Item3.Unwrapped);
    }

    [Fact]
    public void Map_IsNull_PreservesNullPredicate()
    {
        const string sql = "SELECT id FROM users WHERE deleted_at IS NOT NULL";

        var statement = Assert.IsType<S.Statement.QueryStatement>(SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres).Syntax).Item.Head;
        var predicate = Assert.IsType<S.Expr.IsNull>(statement.Where.Value.Unwrapped);

        Assert.True(predicate.Item2);
    }

    [Fact]
    public void Map_SetOperation_ProducesQueryStatement()
    {
        const string sql = "SELECT id FROM active_users UNION SELECT id FROM archived_users";

        var statement = Assert.IsType<S.Statement.QueryStatement>(SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres).Syntax).Item;

        Assert.Single(statement.SetOperations);
        Assert.Equal(S.SetOperator.Union, statement.SetOperations[0].Operator);
    }

    [Fact]
    public void Map_FunctionFilter_ProducesCanonicalFilterExpression()
    {
        const string sql = "SELECT COUNT(id) FILTER (WHERE status = 'open') FROM orders";

        var statement = Assert.IsType<S.Statement.QueryStatement>(SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres).Syntax).Item.Head;
        var filter = Assert.IsType<S.Expr.FilteredAggregate>(statement.Projection[0].Expression.Unwrapped);

        Assert.IsType<S.Expr.FunctionCall>(filter.Item1.Unwrapped);
        Assert.IsType<S.Expr.Binary>(filter.Item2.Unwrapped);
    }

    [Fact]
    public void Map_Window_PreservesPartitionOrderAndFrame()
    {
        const string sql = "SELECT SUM(amount) OVER (PARTITION BY customer_id ORDER BY created_at ASC ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM orders";

        var statement = Assert.IsType<S.Statement.QueryStatement>(SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres).Syntax).Item.Head;
        var windowed = Assert.IsType<S.Expr.Windowed>(statement.Projection[0].Expression.Unwrapped);

        Assert.Single(windowed.Item2.PartitionBy);
        Assert.Single(windowed.Item2.OrderBy);
        Assert.NotNull(windowed.Item2.Frame);
        Assert.Equal(S.WindowFrameUnit.Rows, windowed.Item2.Frame.Value.Unit);
        var frame = windowed.Item2.Frame.Value;
        Assert.Equal(1, Assert.IsType<S.WindowFrameBound.Preceding>(frame.Start).Item.Value);
        Assert.True(frame.End.Value.IsCurrentRow);
    }
}
