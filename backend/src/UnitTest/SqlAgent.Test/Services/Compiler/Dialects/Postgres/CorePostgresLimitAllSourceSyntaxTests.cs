using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CorePostgresLimitAllSourceSyntaxTests
{
    [Fact]
    public void ParseQuery_LimitAll_NormalizesToNoCanonicalLimit()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id FROM users LIMIT ALL",
            SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        Assert.Null(select.Limit);
        Assert.Null(select.Offset);

        var command = Compile(parsed, SqlAgentToolType.Postgres);
        Assert.DoesNotContain("LIMIT", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_LimitAllOffset_PreservesOnlyOffset()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id FROM users LIMIT ALL OFFSET 5",
            SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        Assert.Null(select.Limit);
        Assert.Equal(5, select.Offset?.Value.Value);

        var command = Compile(parsed, SqlAgentToolType.Postgres);
        Assert.DoesNotContain("LIMIT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OFFSET", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Sqlite)]
    public void ParseQuery_LimitAll_RemainsRejectedForOtherLimitDialects(SqlAgentToolType sourceDialect)
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT id FROM users LIMIT ALL",
                sourceDialect));

        Assert.Contains("LIMIT ALL", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("only for PostgreSQL", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(sourceDialect.ToString(), error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_LimitAllAndFetch_RemainMutuallyExclusive()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT id FROM users LIMIT ALL FETCH FIRST 3 ROWS ONLY",
                SqlAgentToolType.Postgres));

        Assert.Contains("LIMIT and FETCH", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cannot be combined", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_LimitAllOffsetAndFetch_RemainMutuallyExclusive()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT id FROM users LIMIT ALL OFFSET 5 ROWS FETCH NEXT 3 ROWS ONLY",
                SqlAgentToolType.Postgres));

        Assert.Contains("LIMIT and FETCH", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("cannot be combined", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseDml_InsertSelectLimitAllOffset_UsesSameSourceDialect()
    {
        var parsed = SqlDocument.ParseDml(
            "INSERT INTO archived_users (id) SELECT id FROM users LIMIT ALL OFFSET 5",
            SqlAgentToolType.Postgres);
        var insert = Assert.IsType<S.Statement.InsertStatement>(parsed.Syntax).Item;
        var source = Assert.IsType<S.InsertInput.QuerySource>(insert.Input);
        var select = source.Item;

        Assert.Null(select.Limit);
        Assert.Equal(5, select.Offset?.Value.Value);
    }

    private static HsSqlCore.Compiler.Core.Compilation.CompiledSqlCommand Compile(
        SqlDocument parsed,
        SqlAgentToolType targetProvider) =>
        SqlCoreFacade.CompileQuery(
            parsed,
            targetProvider,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());
}
