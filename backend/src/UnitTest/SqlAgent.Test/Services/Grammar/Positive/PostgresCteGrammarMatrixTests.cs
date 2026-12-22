using System;
using System.Collections.Generic;
using System.Linq;
using HsSqlCore.Compiler;
using HsSqlCore.Compiler.Core.Pipeline;
using HsSqlCore.Compiler.Enums;
using HsSqlCore.Compiler.SqlParsing;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class PostgresCteGrammarMatrixTests
{
    private static readonly (string Name, string Sql, string RenderedFragment, string TablesCsv, int ProjectionWidth)[] Bodies =
    [
        ("plain", "SELECT id FROM users", "FROM \"users\"", "users", 1),
        ("where-ilike", "SELECT id FROM users WHERE name ILIKE 'a%'", "ILIKE", "users", 1),
        ("join-on", "SELECT u.id FROM users u JOIN accounts a ON a.user_id = u.id", " JOIN ", "users,accounts", 1),
        ("join-using", "SELECT id FROM users JOIN accounts USING (id)", "USING (", "users,accounts", 1),
        ("group-having", "SELECT user_id AS id FROM orders GROUP BY user_id HAVING COUNT(*) > 0", "HAVING", "orders", 1),
        ("window", "SELECT id, LAG(id) OVER (ORDER BY id) AS previous_id FROM users", " OVER (", "users", 2),
        ("filter", "SELECT user_id AS id, SUM(amount) FILTER (WHERE status = 'open') AS total FROM orders GROUP BY user_id", "FILTER (WHERE", "orders", 2),
        ("subquery", "SELECT id FROM users WHERE id IN (SELECT user_id FROM orders)", " IN (", "users,orders", 1),
        ("set-operation", "SELECT id FROM users UNION SELECT user_id AS id FROM orders", "UNION", "users,orders", 1),
        ("order-limit-offset", "SELECT id FROM users ORDER BY id LIMIT 10 OFFSET 1", "LIMIT", "users", 1),
        ("postfix-cast", "SELECT id FROM events WHERE created_at::date >= DATE '2026-01-01'", "CAST", "events", 1),
        ("interval", "SELECT id FROM events WHERE created_at >= CURRENT_TIMESTAMP - INTERVAL '1 day'", "INTERVAL", "events", 1)
    ];

    private static readonly string[] RootShapes =
    [
        "simple",
        "column-alias",
        "multiple",
        "root-union",
        "nested-cte",
        "subquery-reference",
        "physical-table-join",
        "quoted-identifier",
        "root-order-limit"
    ];

    public static IEnumerable<object[]> CteGrammarMatrix()
    {
        foreach (var body in Bodies)
        {
            foreach (var rootShape in RootShapes)
            {
                var sql = Wrap(rootShape, body.Sql, body.ProjectionWidth);
                var expectedTables = rootShape == "physical-table-join"
                    ? MergeTables(body.TablesCsv, "audit_log")
                    : body.TablesCsv;

                yield return
                [
                    $"{rootShape}/{body.Name}",
                    rootShape,
                    body.Name,
                    sql,
                    body.RenderedFragment,
                    expectedTables,
                    body.ProjectionWidth
                ];
            }
        }
    }

    [Theory]
    [MemberData(nameof(CteGrammarMatrix))]
    public void NonRecursiveCteGrammarMatrix_PreservesAstFactsAndRenderedSemantics(
        string name,
        string rootShape,
        string bodyShape,
        string sql,
        string expectedBodyRenderedFragment,
        string expectedTablesCsv,
        int projectionWidth)
    {
        var parsed = SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres);
        var root = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        AssertRootShape(parsed.Syntax, root, rootShape, projectionWidth);
        var effectiveBody = EffectiveBody(root, rootShape);
        AssertBodyShape(effectiveBody, bodyShape);

        var facts = SqlCoreInspection.GetQueryFacts(parsed);
        var expectedTables = expectedTablesCsv.Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        Assert.Equal(expectedTables.Length, facts.ReferencedTables.Count);
        foreach (var table in expectedTables)
        {
            Assert.Contains(
                facts.ReferencedTables,
                actual => string.Equals(actual, table, StringComparison.OrdinalIgnoreCase));
        }

        var command = SqlCoreFacade.CompileQuery(sql, SqlAgentToolType.Postgres, SqlAgentToolType.Postgres, new SqlPlanValidationContext("postgres-cte-grammar-matrix-v1"), new SqlExecutionPlanPolicy(), TestContext.Current.CancellationToken);

        var rendered = command.Sql
            ?? throw new Xunit.Sdk.XunitException($"{name} compiled with a null SQL string.");
        Assert.False(string.IsNullOrWhiteSpace(rendered), name);
        Assert.Contains("WITH", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedBodyRenderedFragment, rendered, StringComparison.OrdinalIgnoreCase);

        if (rootShape == "quoted-identifier")
            Assert.Contains("\"CaseCte\"", rendered, StringComparison.Ordinal);
        if (rootShape == "root-union")
            Assert.Contains("UNION ALL", rendered, StringComparison.OrdinalIgnoreCase);
    }

    private static string Wrap(string rootShape, string body, int projectionWidth) =>
        rootShape switch
        {
            "simple" => $"WITH x AS ({body}) SELECT id FROM x",
            "column-alias" => $"WITH x({ColumnAliases(projectionWidth)}) AS ({body}) SELECT id FROM x",
            "multiple" => $"WITH x AS ({body}), y AS (SELECT id FROM x) SELECT id FROM y",
            "root-union" => $"WITH x AS ({body}) SELECT id FROM x UNION ALL SELECT id FROM x",
            "nested-cte" => $"WITH x AS (WITH y AS ({body}) SELECT id FROM y) SELECT id FROM x",
            "subquery-reference" => $"WITH x AS ({body}) SELECT q.id FROM (SELECT id FROM x) q",
            "physical-table-join" => $"WITH x AS ({body}) SELECT x.id FROM x JOIN audit_log a ON a.id = x.id",
            "quoted-identifier" => $"WITH \"CaseCte\" AS ({body}) SELECT id FROM \"CaseCte\"",
            "root-order-limit" => $"WITH x AS ({body}) SELECT id FROM x ORDER BY id LIMIT 3 OFFSET 1",
            _ => throw new ArgumentOutOfRangeException(nameof(rootShape), rootShape, null)
        };

    private static string ColumnAliases(int projectionWidth) =>
        string.Join(
            ", ",
            Enumerable.Range(1, projectionWidth)
                .Select(index => index == 1 ? "id" : $"extra_{index}"));

    private static string MergeTables(string tablesCsv, string extra) =>
        string.Join(
            ",",
            tablesCsv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Append(extra)
                .Distinct(StringComparer.OrdinalIgnoreCase));

    private static S.Query EffectiveBody(S.Query root, string rootShape)
    {
        var outer = rootShape == "multiple"
            ? root.Head.Ctes[0]
            : Assert.Single(root.Head.Ctes);

        if (rootShape != "nested-cte")
            return outer.Query;

        var nestedHead = outer.Query;
        var inner = Assert.Single(nestedHead.Head.Ctes);
        return inner.Query;
    }

    private static void AssertRootShape(
        S.Statement statement,
        S.Query root,
        string rootShape,
        int projectionWidth)
    {
        switch (rootShape)
        {
            case "simple":
                Assert.Single(root.Head.Ctes);
                break;
            case "column-alias":
                Assert.Single(root.Head.Ctes);
                Assert.Equal(projectionWidth, root.Head.Ctes[0].ColumnAliases.Length);
                break;
            case "multiple":
                Assert.Equal(2, root.Head.Ctes.Length);
                break;
            case "root-union":
                Assert.Single(root.Head.Ctes);
                var setQuery = Assert.IsType<S.Statement.QueryStatement>(statement).Item;
                Assert.Single(setQuery.SetOperations);
                Assert.Equal(S.SetOperator.UnionAll, setQuery.SetOperations[0].Operator);
                break;
            case "nested-cte":
                Assert.Single(root.Head.Ctes);
                Assert.Single(root.Head.Ctes[0].Query.Head.Ctes);
                break;
            case "subquery-reference":
                Assert.Single(root.Head.Ctes);
                Assert.IsType<S.TableSource.DerivedTable>(root.Head.From.Value);
                break;
            case "physical-table-join":
                Assert.Single(root.Head.Ctes);
                Assert.Single(root.Head.Joins);
                Assert.NotNull(root.Head.Joins[0].Predicate);
                break;
            case "quoted-identifier":
                Assert.Single(root.Head.Ctes);
                var part = root.Head.Ctes[0].Name;
                Assert.True(part.WasQuoted);
                Assert.Equal("CaseCte", part.Value);
                break;
            case "root-order-limit":
                Assert.Single(root.Head.Ctes);
                Assert.NotEmpty(root.OrderBy);
                Assert.Equal(3, root.Limit.Value.Value);
                Assert.Equal(1, root.Offset.Value.Value);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(rootShape), rootShape, null);
        }
    }

    private static void AssertBodyShape(S.Query body, string bodyShape)
    {
        var head = body;

        switch (bodyShape)
        {
            case "plain":
                Assert.NotNull(head.Head.From);
                break;
            case "where-ilike":
                Assert.NotNull(head.Head.Where);
                break;
            case "join-on":
                Assert.Single(head.Head.Joins);
                Assert.NotNull(head.Head.Joins[0].Predicate);
                Assert.Null(head.Head.Joins[0].UsingColumns);
                break;
            case "join-using":
                Assert.Single(head.Head.Joins);
                Assert.Null(head.Head.Joins[0].Predicate);
                Assert.Single(head.Head.Joins[0].UsingColumns.Value);
                break;
            case "group-having":
                Assert.NotEmpty(head.Head.GroupBy);
                Assert.NotNull(head.Head.Having);
                break;
            case "window":
                Assert.Contains(head.Head.Projection, item => ContainsNode<S.Expr.Windowed>(item.Expression));
                break;
            case "filter":
                Assert.Contains(head.Head.Projection, item => ContainsNode<S.Expr.FilteredAggregate>(item.Expression));
                break;
            case "subquery":
                Assert.True(ContainsNode<S.Expr.InSubquery>(head.Head.Where.Value));
                break;
            case "set-operation":
                var setQuery = body;
                Assert.Single(setQuery.SetOperations);
                Assert.Equal(S.SetOperator.Union, setQuery.SetOperations[0].Operator);
                break;
            case "order-limit-offset":
                Assert.NotEmpty(body.OrderBy);
                Assert.Equal(10, body.Limit.Value.Value);
                Assert.Equal(1, body.Offset.Value.Value);
                break;
            case "postfix-cast":
                Assert.True(ContainsNode<S.Expr.Cast>(head.Head.Where.Value));
                break;
            case "interval":
                Assert.True(ContainsNode<S.Expr.Interval>(head.Head.Where.Value));
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(bodyShape), bodyShape, null);
        }
    }

    private static bool ContainsNode<T>(S.Expr? expression)
        where T : S.Expr
    {
        if (expression is null)
            return false;
        expression = expression.Unwrapped;
        if (expression is T)
            return true;

        return expression switch
        {
            S.Expr.Unary unary => ContainsNode<T>(unary.Item2),
            S.Expr.Binary binary => ContainsNode<T>(binary.Item2) || ContainsNode<T>(binary.Item3),
            S.Expr.FunctionCall function => function.Item.Arguments.Any(ContainsNode<T>),
            S.Expr.FilteredAggregate filter => ContainsNode<T>(filter.Item1) || ContainsNode<T>(filter.Item2),
            S.Expr.Windowed windowed when windowed.Item2 is not null =>
                ContainsNode<T>(windowed.Item1)
                || windowed.Item2.PartitionBy.Any(ContainsNode<T>)
                || windowed.Item2.OrderBy.Any(item => ContainsNode<T>(item.Expression)),
            S.Expr.Cast cast => ContainsNode<T>(cast.Item1),
            S.Expr.Extract extract => ContainsNode<T>(extract.Item2),
            S.Expr.InList @in => ContainsNode<T>(@in.Item1) || @in.Item2.Items.Any(ContainsNode<T>),
            S.Expr.Between between => ContainsNode<T>(between.Item1)
                || ContainsNode<T>(between.Item2)
                || ContainsNode<T>(between.Item3),
            S.Expr.IsNull isNull => ContainsNode<T>(isNull.Item1),
            _ => false
        };
    }
}
