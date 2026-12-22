using HsSqlCore.Compiler;
using HsSqlCore.Compiler.Core.Pipeline;
using HsSqlCore.Compiler.Enums;
using HsSqlCore.Compiler.Models;
using HsSqlCore.Compiler.SqlParsing;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class PostgresNativeCapabilityGrammarMatrixTests
{
    private sealed record SelectMode(
        string Sql,
        bool DistinctOn);

    private sealed record LateralShape(
        string Sql,
        string? RenderedMarker);

    private sealed record OrderingShape(
        string Sql,
        S.NullOrdering Expected);

    private sealed record FetchShape(
        string Sql,
        bool WithTies);

    private static readonly SqlProviderCapabilityProfile Profile =
        new(
            SqlAgentToolType.Postgres,
            ServerVersion: new Version(13, 0));

    private static readonly GrammarVariant<Func<string, string>>[] Placements =
    [
        new(
            "root",
            query => query),
        new(
            "cte-body",
            query => $"WITH native AS ({query}) SELECT id FROM native")
    ];

    private static readonly GrammarVariant<SelectMode>[] SelectModes =
    [
        new(
            "plain",
            new SelectMode(
                "SELECT u.id AS id",
                false)),
        new(
            "distinct-on",
            new SelectMode(
                "SELECT DISTINCT ON (u.id) u.id AS id",
                true))
    ];

    private static readonly GrammarVariant<LateralShape>[] LateralShapes =
    [
        new(
            "no-lateral",
            new LateralShape(
                " FROM users u",
                null)),
        new(
            "cross-lateral",
            new LateralShape(
                " FROM users u CROSS JOIN LATERAL (SELECT u.id AS id) q",
                "CROSS JOIN LATERAL")),
        new(
            "left-lateral",
            new LateralShape(
                " FROM users u LEFT JOIN LATERAL (SELECT u.id AS id) q ON TRUE",
                "LEFT JOIN LATERAL"))
    ];

    private static readonly GrammarVariant<OrderingShape>[] OrderingShapes =
    [
        new(
            "default-null-order",
            new OrderingShape(
                "",
                S.NullOrdering.Default)),
        new(
            "nulls-first",
            new OrderingShape(
                " NULLS FIRST",
                S.NullOrdering.NullsFirst)),
        new(
            "nulls-last",
            new OrderingShape(
                " NULLS LAST",
                S.NullOrdering.NullsLast))
    ];

    private static readonly GrammarVariant<FetchShape>[] FetchShapes =
    [
        new(
            "no-fetch",
            new FetchShape(
                "",
                false)),
        new(
            "fetch-with-ties",
            new FetchShape(
                " FETCH FIRST 5 ROWS WITH TIES",
                true))
    ];

    public static IEnumerable<object?[]> PostgresNativeCapabilityMatrix()
    {
        foreach (var (placement, select, lateral, ordering, fetch) in
                 SyntaxGrammarMatrix.Product(
                     Placements,
                     SelectModes,
                     LateralShapes,
                     OrderingShapes,
                     FetchShapes))
        {
            var nativeQuery =
                select.Value.Sql +
                lateral.Value.Sql +
                " ORDER BY u.id" +
                ordering.Value.Sql +
                fetch.Value.Sql;

            yield return
            [
                SyntaxGrammarMatrix.CaseName(
                    "postgres-native",
                    placement.Name,
                    select.Name,
                    lateral.Name,
                    ordering.Name,
                    fetch.Name),
                placement.Name,
                placement.Value(nativeQuery),
                select.Value.DistinctOn,
                lateral.Value.RenderedMarker,
                ordering.Value.Expected,
                fetch.Value.WithTies
            ];
        }
    }

    [Fact]
    public void PostgresNativeCapabilityMatrix_IsCartesianAndCollisionFree()
    {
        var cases = PostgresNativeCapabilityMatrix().ToArray();
        var expectedCount = SyntaxGrammarMatrix.ProductCount(
            Placements,
            SelectModes,
            LateralShapes,
            OrderingShapes,
            FetchShapes);

        Assert.Equal(72, expectedCount);
        Assert.Equal(expectedCount, cases.Length);
        Assert.Equal(
            expectedCount,
            cases.Select(item => Assert.IsType<string>(item[0]))
                .Distinct(StringComparer.Ordinal)
                .Count());
        Assert.Equal(
            expectedCount,
            cases.Select(item => Assert.IsType<string>(item[2]))
                .Distinct(StringComparer.Ordinal)
                .Count());
    }

    [Theory]
    [MemberData(nameof(PostgresNativeCapabilityMatrix))]
    public void PostgresNativeCapabilityMatrix_ParsesBindsValidatesCompilesAndRenders(
        string name,
        string placement,
        string sql,
        bool expectedDistinctOn,
        string? lateralRenderedMarker,
        S.NullOrdering expectedNullOrdering,
        bool expectedFetchWithTies)
    {
        var parsed = SqlDocument.ParseQuery(
            sql,
            SqlAgentToolType.Postgres,
            Profile);
        var native = NativeSelect(
            parsed.Syntax,
            placement);

        Assert.Equal(expectedDistinctOn, native.Head.DistinctOn is not null);
        Assert.Equal(
            expectedDistinctOn ? 1 : 0,
            native.Head.DistinctOn?.Value.Length ?? 0);

        var order = Assert.Single(native.OrderBy);
        Assert.Equal(expectedNullOrdering, order.NullOrdering);
        Assert.Equal(expectedFetchWithTies, native.FetchWithTies);

        if (expectedFetchWithTies)
            Assert.Equal(5, native.Limit?.Value.Value);
        else
            Assert.False(native.Limit is not null);

        if (lateralRenderedMarker is null)
        {
            Assert.Empty(native.Head.Joins);
        }
        else
        {
            var join = Assert.Single(native.Head.Joins);
            Assert.IsType<S.TableSource.LateralDerivedTable>(join.Source);
        }

        var facts = SqlCoreInspection.GetQueryFacts(parsed);
        Assert.Single(facts.ReferencedTables);
        Assert.Contains(
            facts.ReferencedTables,
            table => string.Equals(
                table,
                "users",
                StringComparison.OrdinalIgnoreCase));

        var command = SqlCoreFacade.CompileQuery(
            sql,
            SqlAgentToolType.Postgres,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext(
                "postgres-native-capability-grammar-matrix-v1"),
            new SqlExecutionPlanPolicy(),
            Profile,
            Profile);

        Assert.False(string.IsNullOrWhiteSpace(command.Sql), name);
        Assert.Contains("ORDER BY", command.Sql, StringComparison.OrdinalIgnoreCase);

        if (placement == "cte-body")
            Assert.Contains("WITH", command.Sql, StringComparison.OrdinalIgnoreCase);

        if (expectedDistinctOn)
            Assert.Contains("DISTINCT ON", command.Sql, StringComparison.OrdinalIgnoreCase);

        if (lateralRenderedMarker is not null)
            Assert.Contains(
                lateralRenderedMarker,
                command.Sql,
                StringComparison.OrdinalIgnoreCase);

        if (expectedNullOrdering == S.NullOrdering.NullsFirst)
            Assert.Contains("NULLS FIRST", command.Sql, StringComparison.OrdinalIgnoreCase);

        if (expectedNullOrdering == S.NullOrdering.NullsLast)
            Assert.Contains("NULLS LAST", command.Sql, StringComparison.OrdinalIgnoreCase);

        if (expectedFetchWithTies)
        {
            Assert.Contains("WITH TIES", command.Sql, StringComparison.OrdinalIgnoreCase);
            Assert.True(
                command.Parameters.Any(parameter =>
                    SyntaxGrammarMatrix.IntegerParameterEquals(
                        parameter.Value,
                        5L)),
                name);
        }
    }

    private static S.Query NativeSelect(
        S.Statement statement,
        string placement)
    {
        var root = Assert.IsType<S.Statement.QueryStatement>(statement).Item;
        if (placement == "root")
            return root;

        var cte = Assert.Single(root.Head.Ctes);
        return cte.Query;
    }
}
