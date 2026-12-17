using HsSqlAgent.SqlCore;
using HsSqlAgent.SqlCore.Core.Compilation;
using HsSqlAgent.SqlCore.Core.Pipeline;
using HsSqlAgent.SqlCore.Enums;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class NegativeTablePolicyMatrixTests
{
    private sealed record TablePolicyShape(
        string Name,
        string Sql,
        string[] BaselineAllowedTables,
        string[] RestrictedAllowedTables,
        string ForbiddenTable);

    private static readonly GrammarVariant<SqlAgentToolType>[] Dialects =
    [
        new("postgres", SqlAgentToolType.Postgres),
        new("mysql", SqlAgentToolType.MySQL),
        new("sqlserver", SqlAgentToolType.MsSqlServer),
        new("sqlite", SqlAgentToolType.Sqlite),
        new("oracle", SqlAgentToolType.Oracle),
        new("firebird", SqlAgentToolType.Firebird)
    ];

    private static readonly GrammarVariant<TablePolicyShape>[] Shapes =
    [
        new(
            "root-table",
            new(
                "root-table",
                "SELECT id FROM users",
                ["users"],
                ["orders"],
                "users")),
        new(
            "join-table",
            new(
                "join-table",
                "SELECT users.id FROM users JOIN orders ON users.id = orders.user_id",
                ["users", "orders"],
                ["users"],
                "orders")),
        new(
            "cte-physical-table",
            new(
                "cte-physical-table",
                "WITH x AS (SELECT id FROM orders) SELECT id FROM x",
                ["orders"],
                ["users"],
                "orders")),
        new(
            "subquery-table",
            new(
                "subquery-table",
                "SELECT id FROM users WHERE EXISTS (SELECT id FROM orders WHERE orders.user_id = users.id)",
                ["users", "orders"],
                ["users"],
                "orders"))
    ];

    public static IEnumerable<object[]> TablePolicyMutationMatrix()
    {
        foreach (var (dialect, shape) in
                 SyntaxGrammarMatrix.Product(Dialects, Shapes))
        {
            yield return
            [
                SyntaxGrammarMatrix.CaseName(
                    "policy-table",
                    dialect.Name,
                    shape.Name),
                dialect.Value,
                shape.Value.Sql,
                shape.Value.BaselineAllowedTables,
                shape.Value.RestrictedAllowedTables,
                shape.Value.ForbiddenTable
            ];
        }
    }

    [Fact]
    public void TablePolicyMutationMatrix_IsCartesianAndCollisionFree()
    {
        var cases = TablePolicyMutationMatrix().ToArray();
        var expectedCount = Dialects.Length * Shapes.Length;

        Assert.Equal(24, expectedCount);
        Assert.Equal(expectedCount, cases.Length);
        Assert.Equal(
            expectedCount,
            cases.Select(item => Assert.IsType<string>(item[0]))
                .Distinct(StringComparer.Ordinal)
                .Count());
    }

    [Theory]
    [MemberData(nameof(TablePolicyMutationMatrix))]
    public void TablePolicyMutationMatrix_BaselineAllowsAllPhysicalTablesButRestrictedPolicyFailsClosed(
        string name,
        SqlAgentToolType dialect,
        string sql,
        string[] baselineAllowedTables,
        string[] restrictedAllowedTables,
        string forbiddenTable)
    {
        var baseline = Compile(
            sql,
            dialect,
            baselineAllowedTables);

        Assert.False(string.IsNullOrWhiteSpace(baseline.Sql), name);

        var error = Record.Exception(
            () => Compile(
                sql,
                dialect,
                restrictedAllowedTables));

        Assert.NotNull(error);
        Assert.Equal(typeof(UnauthorizedAccessException), error.GetType());
        Assert.Contains(
            forbiddenTable,
            error.Message,
            StringComparison.OrdinalIgnoreCase);

        var diagnostic = SyntaxGrammarMatrix.RequireTypedDiagnostic(error);

        Assert.Equal("SQL_POLICY_TABLE_NOT_ALLOWED", diagnostic.Code);
        Assert.Equal(SqlDiagnosticStage.Policy, diagnostic.Stage);
        Assert.Equal(SqlDiagnosticCategory.Policy, diagnostic.Category);
        Assert.NotNull(diagnostic.Span);
        Assert.True(diagnostic.Span.Start >= 0, name);
        Assert.True(diagnostic.Span.Length > 0, name);
        Assert.True(diagnostic.Span.End <= sql.Length, name);

        var actualSpanText = sql.Substring(
            diagnostic.Span.Start,
            diagnostic.Span.Length);

        Assert.Equal(
            forbiddenTable,
            actualSpanText,
            ignoreCase: true);
    }


    public static IEnumerable<object[]> NestedPolicyDialects() =>
        Dialects.Select(item => new object[] { item.Value });

    [Theory]
    [MemberData(nameof(NestedPolicyDialects))]
    public void IterativePolicyTraversal_DoesNotSkipNestedExistsTable(
        SqlAgentToolType dialect)
    {
        const string sql = "SELECT id FROM users WHERE EXISTS "
            + "(SELECT id FROM orders WHERE EXISTS (SELECT id FROM archived_users))";

        Assert.NotEmpty(Compile(sql, dialect, ["users", "orders", "archived_users"]).Sql);

        var error = Assert.Throws<UnauthorizedAccessException>(
            () => Compile(sql, dialect, ["users", "orders"]));
        Assert.Contains("archived_users", error.Message, StringComparison.OrdinalIgnoreCase);
        var diagnostic = SyntaxGrammarMatrix.RequireTypedDiagnostic(error);
        Assert.Equal("SQL_POLICY_TABLE_NOT_ALLOWED", diagnostic.Code);
        Assert.Equal(SqlDiagnosticStage.Policy, diagnostic.Stage);
    }

    [Theory]
    [MemberData(nameof(NestedPolicyDialects))]
    public void IterativePolicyTraversal_PreservesFirstCteErrorBeforeMainSelect(
        SqlAgentToolType dialect)
    {
        const string sql = "WITH x AS (SELECT id FROM orders) "
            + "SELECT id FROM users WHERE EXISTS (SELECT id FROM archived_users)";

        Assert.NotEmpty(Compile(sql, dialect, ["users", "orders", "archived_users"]).Sql);
        var error = Assert.Throws<UnauthorizedAccessException>(
            () => Compile(sql, dialect, ["users"]));

        // The original recursive policy validator walks CTEs before the
        // main SELECT, preserving which forbidden table is reported first.
        Assert.Contains("orders", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("SQL_POLICY_TABLE_NOT_ALLOWED",
            SyntaxGrammarMatrix.RequireTypedDiagnostic(error).Code);
    }

    [Fact]
    public void ValidationContextRetainsOriginalTablePolicyAfterCallerMutation()
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "users" };
        var context = new SqlPlanValidationContext("immutable-table-policy", allowed);
        var derived = context.WithSchemaSnapshot(new SqlSchemaSnapshot(
            SqlAgentToolType.Postgres, "catalog-v1",
            [new SqlSchemaTable("users", ["id"]), new SqlSchemaTable("orders", ["id"])]));

        allowed.Clear();
        allowed.Add("orders");

        foreach (var validation in new[] { context, derived })
        {
            Assert.NotEmpty(SqlCoreFacade.CompileQuery("SELECT id FROM users",
                SqlAgentToolType.Postgres, SqlAgentToolType.Postgres,
                validation, new SqlExecutionPlanPolicy()).Sql);
            var error = Assert.Throws<UnauthorizedAccessException>(() =>
                SqlCoreFacade.CompileQuery("SELECT id FROM orders",
                    SqlAgentToolType.Postgres, SqlAgentToolType.Postgres,
                    validation, new SqlExecutionPlanPolicy()));
            Assert.Equal("SQL_POLICY_TABLE_NOT_ALLOWED",
                SyntaxGrammarMatrix.RequireTypedDiagnostic(error).Code);
            Assert.Throws<UnauthorizedAccessException>(() => SqlCoreFacade.CompileDml(
                "DELETE FROM orders WHERE id = 1", SqlAgentToolType.Postgres,
                SqlAgentToolType.Postgres, validation));
        }
    }

    private static CompiledSqlCommand Compile(
        string sql,
        SqlAgentToolType dialect,
        IEnumerable<string> allowedTables)
    {
        var allowed = new HashSet<string>(
            allowedTables,
            StringComparer.OrdinalIgnoreCase);

        return CoreSqlCompiler.CreateDefault().Compile(
            CoreSqlTextParser.ParseQuery(
                sql,
                dialect),
            dialect,
            new SqlPlanValidationContext(
                "negative-table-policy-matrix-v1",
                allowed),
            new SqlExecutionPlanPolicy());
    }
}
