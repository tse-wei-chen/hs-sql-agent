using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public class SqlDocumentTests
{
    [Fact]
    public void DeepPostgresSetRoundTrip_UsesHeapContinuationsForBothAstAdapters()
    {
        // This intentionally goes through the *public* compatibility parser
        // and public parsed-AST compiler, not only the internal native F# path.
        const int depth = 512;
        var sql = "SELECT id FROM users WHERE id = 1";
        for (var i = 2; i <= depth; i++)
            sql = $"SELECT id FROM users WHERE id = {i} UNION ({sql})";

        var parsed = SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres);
        var command = SqlCoreFacade.CompileQuery(
            parsed, SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("public-deep-set-round-trip-v1"),
            new SqlExecutionPlanPolicy());

        Assert.NotEmpty(command.Sql);
        Assert.Equal(depth - 1, command.Sql.Split(" UNION ", StringSplitOptions.None).Length - 1);
        Assert.Equal(depth, command.Parameters.Count());
        Assert.Equal(Enumerable.Range(1, depth).Reverse().Select(i => (long)i),
            command.Parameters.Select(value => Convert.ToInt64(value.Value)));
    }

    [Fact]
    public void ParseQuery_BuildsCoreAstWithRealSourceSpansAndQuoteIntent()
    {
        const string sql = "SELECT \"UserId\" FROM \"App\".\"Users\" WHERE \"UserId\" = 7";
        var parsed = SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var projection = Assert.IsType<S.Expr.Column>(Assert.Single(select.Head.Projection).Expression.Unwrapped);
        var source = Assert.IsType<S.TableSource.NamedTable>(select.Head.From.Value);

        Assert.Equal(0, select.Span.Start);
        Assert.Equal(sql.Length, select.Span.End);
        Assert.True(projection.Item.Parts[0].WasQuoted);
        Assert.Equal("UserId", projection.Item.Parts[0].Value);
        Assert.All(source.Item1.Parts, part => Assert.True(part.WasQuoted));
        Assert.Equal(["App", "Users"], source.Item1.Parts.Select(part => part.Value).ToArray());
    }

    [Fact]
    public void ParseQuery_PreservesProjectionAndTableAliasQuoteIntent()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id AS \"DisplayName\" FROM users AS \"UserScope\"",
            SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var projectionAlias = Assert.Single(select.Head.Projection).Alias?.Value;
        var tableAlias = Assert.IsType<S.TableSource.NamedTable>(select.Head.From.Value).Item2?.Value;

        Assert.NotNull(projectionAlias);
        Assert.Equal("DisplayName", projectionAlias.Value);
        Assert.True(projectionAlias.WasQuoted);
        Assert.NotNull(tableAlias);
        Assert.Equal("UserScope", tableAlias.Value);
        Assert.True(tableAlias.WasQuoted);
    }

    [Fact]
    public void Compile_PostgresAliases_PreserveQuotedCaseAndFoldUnquotedCase()
    {
        var quoted = SqlCoreFacade.CompileQuery(
            SqlDocument.ParseQuery(
                "SELECT id AS \"DisplayName\" FROM users AS \"UserScope\"",
                SqlAgentToolType.Postgres),
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());
        Assert.Contains("\"DisplayName\"", quoted.Sql, StringComparison.Ordinal);
        Assert.Contains("\"UserScope\"", quoted.Sql, StringComparison.Ordinal);

        var unquoted = SqlCoreFacade.CompileQuery(
            SqlDocument.ParseQuery(
                "SELECT id AS DisplayName FROM users AS UserScope",
                SqlAgentToolType.Postgres),
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());
        Assert.Contains("\"displayname\"", unquoted.Sql, StringComparison.Ordinal);
        Assert.Contains("\"userscope\"", unquoted.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"DisplayName\"", unquoted.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("\"UserScope\"", unquoted.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_PostgresDerivedAlias_PreservesQuotedCase()
    {
        var command = SqlCoreFacade.CompileQuery(
            SqlDocument.ParseQuery(
                "SELECT \"DerivedScope\".id FROM (SELECT id FROM users) AS \"DerivedScope\"",
                SqlAgentToolType.Postgres),
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());

        Assert.Contains("\"DerivedScope\"", command.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseQuery_InIdentifier_PreservesColumnSemanticsInsteadOfCoercingLiteral()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id FROM users WHERE id IN (other_id)",
            SqlAgentToolType.Postgres);
        var predicate = Assert.IsType<S.Expr.InList>(Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item.Head.Where.Value.Unwrapped);
        Assert.IsType<S.Expr.Column>(predicate.Item1.Unwrapped);
        var item = Assert.IsType<S.Expr.Column>(Assert.Single(predicate.Item2.Items).Unwrapped);
        Assert.Equal("other_id", Assert.Single(item.Item.Parts).Value);
    }

    [Fact]
    public void ParseQuery_DateNamedColumn_IsNotMisreadAsTypedLiteral()
    {
        var parsed = SqlDocument.ParseQuery("SELECT date FROM events", SqlAgentToolType.Postgres);
        var expression = Assert.IsType<S.Expr.Column>(Assert.Single(Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item.Head.Projection).Expression.Unwrapped);
        Assert.Equal("date", Assert.Single(expression.Item.Parts).Value, ignoreCase: true);
    }

    [Fact]
    public void ParseQuery_DateFunction_IsParsedAsFunctionInsteadOfTypedLiteral()
    {
        var parsed = SqlDocument.ParseQuery("SELECT DATE(created_at) FROM events", SqlAgentToolType.MySQL);
        var expression = Assert.IsType<S.Expr.FunctionCall>(Assert.Single(Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item.Head.Projection).Expression.Unwrapped).Item;
        Assert.Equal("DATE", Assert.Single(expression.Name.Parts).Value, ignoreCase: true);
        Assert.Single(expression.Arguments);
    }

    [Fact]
    public void ParseQuery_TypedDateLiteral_RemainsLiteral()
    {
        var parsed = SqlDocument.ParseQuery("SELECT DATE '2026-08-23'", SqlAgentToolType.Postgres);
        Assert.IsType<S.Expr.Literal>(Assert.Single(Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item.Head.Projection).Expression.Unwrapped);
    }

    [Fact]
    public void Compile_MySqlDateFunction_PreservesNativeSemantics()
    {
        var command = SqlCoreFacade.CompileQuery(
            SqlDocument.ParseQuery(
                "SELECT DATE(created_at) FROM events",
                SqlAgentToolType.MySQL),
            SqlAgentToolType.MySQL,
            new SqlPlanValidationContext("mysql-date-function-v1"),
            new SqlExecutionPlanPolicy());

        Assert.Contains("DATE(", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_MySqlDateFunction_CrossProviderRemainsFailClosed()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileQuery(
                SqlDocument.ParseQuery(
                    "SELECT DATE(created_at) FROM events",
                    SqlAgentToolType.MySQL),
                SqlAgentToolType.Postgres,
                new SqlPlanValidationContext("mysql-date-function-cross-v1"),
                new SqlExecutionPlanPolicy()));

        Assert.Contains("temporal.date_only", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DATE(expr)", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Cross-dialect lowering", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Sqlite)]
    public void ParseQuery_CommaLimit_NormalizesOffsetAndRowCount(SqlAgentToolType sourceDialect)
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT id FROM users LIMIT 5, 10",
            sourceDialect);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;

        Assert.Equal(10, select.Limit?.Value.Value);
        Assert.Equal(5, select.Offset?.Value.Value);

        var command = SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());
        Assert.Contains("LIMIT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OFFSET", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_CommaLimit_IsRejectedForPostgresRawSource()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT id FROM users LIMIT 5, 10",
                SqlAgentToolType.Postgres));

        Assert.Contains("offset,row_count", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MySQL and SQLite", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Sqlite)]
    public void ParseQuery_CommaLimit_CannotAlsoUseSeparateOffset(SqlAgentToolType sourceDialect)
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT id FROM users LIMIT 5, 10 OFFSET 2",
                sourceDialect));

        Assert.Contains("cannot be combined", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OFFSET", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Sqlite)]
    public void ParseDml_InsertSelectCommaLimit_UsesSameSourceDialect(SqlAgentToolType sourceDialect)
    {
        var parsed = SqlDocument.ParseDml(
            "INSERT INTO archived_users (id) SELECT id FROM users LIMIT 5, 10",
            sourceDialect);
        var insert = Assert.IsType<S.Statement.InsertStatement>(parsed.Syntax).Item;
        var source = Assert.IsType<S.InsertInput.QuerySource>(insert.Input);
        var select = source.Item;

        Assert.Equal(10, select.Limit?.Value.Value);
        Assert.Equal(5, select.Offset?.Value.Value);
    }

    [Fact]
    public void ParseQuery_ExtractYear_UsesPortableDatePartFamily()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT EXTRACT(YEAR FROM created_at) FROM events",
            SqlAgentToolType.Postgres);
        var command = SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());
        Assert.Contains("EXTRACT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("YEAR", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_UnknownExtractUnit_FailsClosed()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT EXTRACT(FOOBAR FROM created_at) FROM events",
                SqlAgentToolType.Postgres));
        Assert.Contains("FOOBAR", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_CteColumnAliases_AreModeledInsteadOfDiscarded()
    {
        var parsed = SqlDocument.ParseQuery(
            "WITH recent(id) AS (SELECT id FROM orders) SELECT id FROM recent",
            SqlAgentToolType.Postgres);
        var cte = Assert.Single(Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item.Head.Ctes);
        Assert.Equal("recent", cte.Name.Value);
        Assert.Equal("id", Assert.Single(cte.ColumnAliases).Value);
        Assert.NotEqual(S.SpanModule.unknown, cte.Span);
    }

    [Fact]
    public void ParseQuery_RecursiveCte_PreservesRecursiveScope()
    {
        var parsed = SqlDocument.ParseQuery(
            "WITH RECURSIVE x AS (SELECT 1) SELECT * FROM x",
            SqlAgentToolType.Postgres);
        var cte = Assert.Single(Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item.Head.Ctes);

        Assert.True(cte.RecursiveScope);
    }

    [Fact]
    public void ParseQuery_CommaFrom_IsNormalizedToExplicitCrossJoin()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT a.id FROM a, b WHERE a.id = b.id",
            SqlAgentToolType.Postgres);
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        Assert.Equal("a", Assert.Single(Assert.IsType<S.TableSource.NamedTable>(select.Head.From.Value).Item1.Parts).Value);
        var join = Assert.Single(select.Head.Joins);
        Assert.Equal(S.JoinKind.Cross, join.Kind);
        Assert.Null(join.Predicate);
        Assert.Equal("b", Assert.Single(Assert.IsType<S.TableSource.NamedTable>(join.Source).Item1.Parts).Value);
    }

    [Fact]
    public void ParseQuery_ComplexExpression_BindsAndCompilesWithoutTransportDto()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT SUM(amount) FILTER (WHERE status = 'open') OVER (PARTITION BY customer_id ORDER BY created_at ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM orders WHERE id BETWEEN 1 AND 9",
            SqlAgentToolType.Postgres);
        var command = SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());
        Assert.Contains("FILTER (WHERE", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OVER (PARTITION BY", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(command.Parameters, parameter => Equals(parameter.Value, "open"));
        Assert.Contains(command.Parameters, parameter => Equals(parameter.Value, 1));
        Assert.Contains(command.Parameters, parameter => Equals(parameter.Value, 9));
    }

    [Fact]
    public void ParseDml_UpdateBuildsCorePredicateDirectly()
    {
        const string sql = "UPDATE users SET status = 'disabled' WHERE (id = 7 OR owner_id = other_id) AND deleted_at IS NULL";
        var parsed = SqlDocument.ParseDml(sql, SqlAgentToolType.Postgres);
        var update = Assert.IsType<S.Statement.UpdateStatement>(parsed.Syntax).Item;
        var root = Assert.IsType<S.Expr.Binary>(update.Where.Value.Unwrapped);
        Assert.Equal(S.BinaryOperator.And, root.Item1);
        Assert.IsType<S.Expr.Binary>(root.Item2.Unwrapped);
        Assert.IsType<S.Expr.IsNull>(root.Item3.Unwrapped);
        Assert.Equal(0, parsed.Span.Start);
        Assert.Equal(sql.Length, parsed.Span.End);
    }

    [Fact]
    public void ParseDml_WhereSubqueryUsesSameCoreQueryParser()
    {
        var parsed = SqlDocument.ParseDml(
            "DELETE FROM users WHERE id IN (SELECT user_id FROM blocked_users WHERE active = TRUE)",
            SqlAgentToolType.Postgres);
        var predicate = Assert.IsType<S.Expr.InSubquery>(Assert.IsType<S.Statement.DeleteStatement>(parsed.Syntax).Item.Where.Value.Unwrapped);
        Assert.False(predicate.Item3);
        Assert.NotEmpty(predicate.Item2.Head.Projection);
    }

    [Fact]
    public void ParseDml_UnboundParameterStillFailsClosed()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseDml(
                "UPDATE users SET name = :name WHERE id = 1",
                SqlAgentToolType.Postgres));
        Assert.Contains("Unbound SQL parameter", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseQuery_ProducesFactsFromCoreBinderOnly()
    {
        var parsed = SqlDocument.ParseQuery(
            "WITH x AS (SELECT id FROM audit.events) SELECT x.id FROM x JOIN crm.users u ON x.id = u.id",
            SqlAgentToolType.Postgres);
        var facts = HsSqlCore.Compiler.SqlCoreInspection.GetQueryFacts(parsed);
        Assert.Contains("audit.events", facts.ReferencedTables);
        Assert.Contains("crm.users", facts.ReferencedTables);
        Assert.DoesNotContain("x", facts.ReferencedTables);
    }
}
