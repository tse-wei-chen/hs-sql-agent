using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreSqlServerNativePaginationTests
{
    [Fact]
    public void Compile_OffsetPagination_DoesNotExposeSyntheticRowNumber()
    {
        var command = Compile(
            "SELECT id FROM users ORDER BY id LIMIT 10 OFFSET 5");

        Assert.Contains("ROW_NUMBER()", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AS [id]", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[results_wrapper].[_core_page_0]", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ORDER BY [results_wrapper].[_core_page_row] ASC",
            command.Sql,
            StringComparison.OrdinalIgnoreCase);
        Assert.True(
            command.Sql.LastIndexOf("ORDER BY", StringComparison.OrdinalIgnoreCase) >
            command.Sql.LastIndexOf("WHERE", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            "SELECT * FROM (SELECT",
            command.Sql,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_OffsetPagination_PreservesComputedProjectionAlias()
    {
        var command = Compile(
            "SELECT LOWER(name) AS label FROM users ORDER BY label LIMIT 10 OFFSET 5");

        Assert.Contains("AS [label]", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ROW_NUMBER()", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            "SELECT * FROM (SELECT",
            command.Sql,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_DistinctOffsetPagination_OrdersThroughProjectedValue()
    {
        var command = Compile(
            "SELECT DISTINCT name FROM users ORDER BY name LIMIT 10 OFFSET 5");

        Assert.Contains("SELECT DISTINCT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ROW_NUMBER()", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("_core_page_order_", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_DistinctComputedOffsetPagination_OrdersThroughProjectedExpression()
    {
        var command = Compile(
            "SELECT DISTINCT LOWER(name) AS label FROM users " +
            "ORDER BY LOWER(name) LIMIT 10 OFFSET 5");

        Assert.Contains("SELECT DISTINCT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ROW_NUMBER()", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("_core_page_order_", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AS [label]", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(16)]
    [InlineData(64)]
    public void Compile_OffsetPagination_WideJoin_PreservesJoinOrderAndPaging(int joinCount)
    {
        // OFFSET uses an additional SQL Server SELECT wrapper. Ensure the
        // bounded emitter keeps every join in order, without prefix copies.
        var joins = string.Concat(Enumerable.Range(1, joinCount).Select(index =>
            $" LEFT JOIN users AS j{index} ON u.id = j{index}.id"));
        var sql = "SELECT u.id FROM users AS u" + joins +
                  " WHERE u.id = 41 ORDER BY u.id LIMIT 10 OFFSET 5";

        var command = Compile(sql);

        Assert.Equal(joinCount,
            command.Sql.Split(" LEFT JOIN ", StringSplitOptions.None).Length - 1);
        Assert.Contains("ROW_NUMBER()", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY [results_wrapper].[_core_page_row] ASC",
            command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.True(command.Sql.IndexOf("[j1]", StringComparison.OrdinalIgnoreCase)
            < command.Sql.IndexOf($"[j{joinCount}]", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(64)]
    [InlineData(128)]
    public void Compile_DeepIdenticalExpressions_KeepDistinctPagingProof(int depth)
    {
        // The SQL Server DISTINCT/OFFSET proof uses Expr.equivalent to
        // match the projection and ORDER BY trees, including deep function
        // argument nodes. The iterative comparer must keep the same result.
        string Nested(string inner) =>
            string.Concat(Enumerable.Repeat("LOWER(", depth)) +
            inner + new string(')', depth);

        var expression = Nested("name");
        var command = Compile(
            $"SELECT DISTINCT {expression} AS label FROM users " +
            $"ORDER BY {expression} LIMIT 10 OFFSET 5");

        Assert.Contains("ROW_NUMBER()", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("_core_page_order_", command.Sql, StringComparison.OrdinalIgnoreCase);

        // A different leaf still must fail closed. Equality is structural,
        // not an approximate fingerprint or shape-only comparison.
        var mismatch = Nested("other_name");
        var error = Assert.Throws<SqlCompilationException>(() => Compile(
            $"SELECT DISTINCT {expression} AS label FROM users " +
            $"ORDER BY {mismatch} LIMIT 10 OFFSET 5"));

        Assert.Contains("ORDER BY", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_OffsetWildcardProjection_FailsClosedInsteadOfLeakingSyntheticColumn()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            Compile("SELECT * FROM users ORDER BY id LIMIT 10 OFFSET 5"));

        Assert.Contains("stable name", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("explicit aliases", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_OffsetUnnamedComputedProjection_FailsClosedInsteadOfRenamingOutput()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            Compile("SELECT LOWER(name) FROM users ORDER BY LOWER(name) LIMIT 10 OFFSET 5"));

        Assert.Contains("stable name", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("explicit aliases", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_SetOffsetPagination_DoesNotExposeSyntheticRowNumber()
    {
        var command = Compile(
            "SELECT id FROM users UNION ALL SELECT id FROM archived_users " +
            "ORDER BY id LIMIT 10 OFFSET 5");

        Assert.Contains("UNION ALL", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ROW_NUMBER()", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AS [id]", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(
            "ORDER BY [results_wrapper].[_core_page_row] ASC",
            command.Sql,
            StringComparison.OrdinalIgnoreCase);
        Assert.True(
            command.Sql.LastIndexOf("ORDER BY", StringComparison.OrdinalIgnoreCase) >
            command.Sql.LastIndexOf("WHERE", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            "SELECT * FROM (SELECT *, ROW_NUMBER()",
            command.Sql,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_SetOffsetUnnamedOutput_FailsClosed()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            Compile(
                "SELECT LOWER(name) FROM users UNION ALL " +
                "SELECT LOWER(name) FROM archived_users ORDER BY 1 LIMIT 10 OFFSET 5"));

        Assert.Contains("stable name", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static CompiledSqlCommand Compile(string sql) =>
        SqlCoreFacade.CompileQuery(
            SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres),
            SqlAgentToolType.MsSqlServer,
            new SqlPlanValidationContext("sqlserver-native-pagination-v1"),
            new SqlExecutionPlanPolicy());
}
