using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreStandardOffsetFetchSourceSyntaxTests
{
    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void ParseQuery_StandardFetchWithoutOffset_NormalizesToLimit(SqlAgentToolType sourceDialect)
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id FROM users FETCH FIRST 7 ROWS ONLY",
            sourceDialect);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        Assert.Equal(7, select.Limit?.Value.Value);
        Assert.Null(select.Offset);

        var command = Compile(parsed, SqlAgentToolType.Postgres);
        Assert.Contains("LIMIT", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void ParseQuery_StandardOffsetFetch_NormalizesToCanonicalTail(SqlAgentToolType sourceDialect)
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id FROM users OFFSET 5 ROWS FETCH NEXT 10 ROWS ONLY",
            sourceDialect);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        Assert.Equal(10, select.Limit?.Value.Value);
        Assert.Equal(5, select.Offset?.Value.Value);

        var command = Compile(parsed, SqlAgentToolType.Postgres);
        Assert.Contains("LIMIT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OFFSET", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_PostgresOffsetCanOmitRowKeywordAndFetchCount()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id FROM users OFFSET 5 FETCH FIRST ROW ONLY",
            SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        Assert.Equal(1, select.Limit?.Value.Value);
        Assert.Equal(5, select.Offset?.Value.Value);
    }

    [Fact]
    public void ParseQuery_SqlServerOffsetFetch_RequiresOrderByAndNormalizes()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id FROM users ORDER BY id OFFSET 5 ROWS FETCH NEXT 10 ROWS ONLY",
            SqlAgentToolType.MsSqlServer);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        Assert.Equal(10, select.Limit?.Value.Value);
        Assert.Equal(5, select.Offset?.Value.Value);
        Assert.Single(select.OrderBy);

        var command = Compile(parsed, SqlAgentToolType.Postgres);
        Assert.Contains("LIMIT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OFFSET", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_SqlServerOffsetWithoutOrderBy_FailsAtSourceBoundary()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT id FROM users OFFSET 5 ROWS",
                SqlAgentToolType.MsSqlServer));

        Assert.Contains("ORDER BY", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OFFSET/FETCH", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_SqlServerFetchWithoutOffset_FailsAtSourceBoundary()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT id FROM users ORDER BY id FETCH NEXT 10 ROWS ONLY",
                SqlAgentToolType.MsSqlServer));

        Assert.Contains("preceding OFFSET", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_SqlServerTopCannotShareScopeWithOffsetFetch()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT TOP 3 id FROM users ORDER BY id OFFSET 5 ROWS FETCH NEXT 10 ROWS ONLY",
                SqlAgentToolType.MsSqlServer));

        Assert.Contains("TOP", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OFFSET/FETCH", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Sqlite)]
    public void ParseQuery_FetchSpelling_RemainsRejectedForLimitDialects(SqlAgentToolType sourceDialect)
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT id FROM users FETCH FIRST 5 ROWS ONLY",
                sourceDialect));

        Assert.Contains("FETCH FIRST/NEXT", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(sourceDialect.ToString(), error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Sqlite)]
    public void ParseQuery_FetchIdentifierAndAlias_RemainAvailableOutsideClauseShape(SqlAgentToolType sourceDialect)
    {
        var columnParsed = SqlDocument.ParseQuery(
            "SELECT fetch FROM users",
            sourceDialect);
        var column = Assert.IsType<S.Expr.Column>(
            Assert.Single(Assert.IsType<S.Statement.QueryStatement>(columnParsed.Syntax).Item.Head.Projection).Expression.Unwrapped);
        Assert.Equal("fetch", Assert.Single(column.Item.Parts).Value, ignoreCase: true);

        var aliasParsed = SqlDocument.ParseQuery(
            "SELECT id fetch FROM users",
            sourceDialect);
        var alias = Assert.Single(Assert.IsType<S.Statement.QueryStatement>(aliasParsed.Syntax).Item.Head.Projection).Alias?.Value;
        Assert.NotNull(alias);
        Assert.Equal("fetch", alias.Value, ignoreCase: true);

        var tableAliasParsed = SqlDocument.ParseQuery(
            "SELECT fetch.id FROM users fetch",
            sourceDialect);
        var tableAlias = Assert.IsType<S.TableSource.NamedTable>(
            Assert.IsType<S.Statement.QueryStatement>(tableAliasParsed.Syntax).Item.Head.From.Value).Item2?.Value;
        Assert.NotNull(tableAlias);
        Assert.Equal("fetch", tableAlias.Value, ignoreCase: true);
    }

    [Fact]
    public void ParseQuery_OracleFetchPercent_IsPreservedStructurally()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id FROM users FETCH FIRST 10 PERCENT ROWS ONLY",
            SqlAgentToolType.Oracle);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        Assert.Null(select.Limit);
        Assert.Equal(10m, select.FetchPercent?.Value.Value);
        Assert.False(select.FetchWithTies);
    }

    [Fact]
    public void ParseQuery_PostgresFetchWithTies_IsPreservedStructurally()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id FROM users ORDER BY id FETCH FIRST 10 ROWS WITH TIES",
            SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        Assert.True(select.FetchWithTies);
        Assert.Equal(10, select.Limit?.Value.Value);
        Assert.Single(select.OrderBy);
    }

    [Fact]
    public void ParseDml_InsertSelectStandardOffsetFetch_UsesSameSourceDialect()
    {
        var parsed = SqlDocument.ParseDml(
            "INSERT INTO archived_users (id) SELECT id FROM users OFFSET 5 ROWS FETCH NEXT 10 ROWS ONLY",
            SqlAgentToolType.Oracle);
        var insert = Assert.IsType<S.Statement.InsertStatement>(parsed.Syntax).Item;
        var source = Assert.IsType<S.InsertInput.QuerySource>(insert.Input);
        var select = source.Item;

        Assert.Equal(10, select.Limit?.Value.Value);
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
