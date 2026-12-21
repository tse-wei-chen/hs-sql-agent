using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreLikeEscapeContractTests
{
    [Fact]
    public void Parse_LikeEscape_IsPreservedStructurally()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT name FROM users WHERE name LIKE 'A!_%' ESCAPE '!'",
            SqlAgentToolType.Postgres);

        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var like = Assert.IsType<S.Expr.Like>(select.Head.Where.Value.Unwrapped);

        Assert.False(like.caseInsensitive);
        Assert.Equal('!', S.LikeEscapeModule.value(like.escape.Value));
    }

    [Fact]
    public void Parse_NotLikeEscape_PreservesEscapeOnPredicate()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT name FROM users WHERE name NOT LIKE 'A!_%' ESCAPE '!'",
            SqlAgentToolType.Postgres);

        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var like = Assert.IsType<S.Expr.Like>(select.Head.Where.Value.Unwrapped);

        Assert.True(like.negated);
        Assert.False(like.caseInsensitive);
        Assert.Equal('!', S.LikeEscapeModule.value(like.escape.Value));
    }

    [Fact]
    public void Parse_LikeEscape_RequiresLiteralCharacter()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT name FROM users WHERE name LIKE 'A%' ESCAPE escape_col",
                SqlAgentToolType.Postgres));

        Assert.Contains("ESCAPE", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("string literal", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("!!")]
    public void Parse_LikeEscape_RequiresExactlyOneCharacter(string escape)
    {
        var sql = $"SELECT name FROM users WHERE name LIKE 'A%' ESCAPE '{escape}'";

        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres));

        Assert.Contains("exactly one", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_MySqlNoBackslashEscapes_StillRequiresExplicitEscapeForLike()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT name FROM users WHERE name LIKE 'A%'",
                SqlAgentToolType.MySQL,
                MySqlProfile("NO_BACKSLASH_ESCAPES")));

        Assert.Contains("LIKE", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NO_BACKSLASH_ESCAPES", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ESCAPE", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_MySqlNoBackslashEscapes_WithExplicitEscape_IsAccepted()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT name FROM users WHERE name LIKE 'A!_%' ESCAPE '!'",
            SqlAgentToolType.MySQL,
            MySqlProfile("NO_BACKSLASH_ESCAPES"));

        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var like = Assert.IsType<S.Expr.Like>(select.Head.Where.Value.Unwrapped);

        Assert.Equal('!', S.LikeEscapeModule.value(like.escape.Value));
    }

    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.MsSqlServer)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void Compile_LikeEscape_IsEmittedForEveryTargetProvider(SqlAgentToolType targetProvider)
    {
        var command = CompileQuery(
            "SELECT name FROM users WHERE name LIKE 'A!_%' ESCAPE '!'",
            SqlAgentToolType.Postgres,
            targetProvider);

        Assert.Contains("ESCAPE '!'", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("A!_%", command.Sql, StringComparison.Ordinal);
        Assert.Contains(command.Parameters, parameter => Equals(parameter.Value, "A!_%"));
    }

    [Fact]
    public void Compile_BackslashEscapeToPostgres_UsesExplicitEscapeStringSyntax()
    {
        var command = CompileQuery(
            "SELECT name FROM users WHERE name LIKE 'A\\_%' ESCAPE '\\'",
            SqlAgentToolType.Sqlite,
            SqlAgentToolType.Postgres);

        Assert.Contains("ESCAPE E'\\\\'", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(command.Parameters, parameter => Equals(parameter.Value, "A\\_%"));
    }

    [Fact]
    public void Compile_BackslashEscapeToMySql_DoesNotDependOnTargetSqlMode()
    {
        var command = CompileQuery(
            "SELECT name FROM users WHERE name LIKE 'A\\_%' ESCAPE '\\'",
            SqlAgentToolType.Sqlite,
            SqlAgentToolType.MySQL);

        Assert.Contains("ESCAPE CHAR(92)", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(command.Parameters, parameter => Equals(parameter.Value, "A\\_%"));
    }

    [Fact]
    public void CompileDelete_LikeEscape_UsesDmlLoweringContract()
    {
        var command = SqlCoreFacade.CompileDml(
            SqlDocument.ParseDml(
                "DELETE FROM users WHERE name LIKE 'A!_%' ESCAPE '!'",
                SqlAgentToolType.Postgres),
            SqlAgentToolType.MySQL,
            new SqlPlanValidationContext("policy-v1"));

        Assert.Contains("DELETE", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ESCAPE '!'", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(command.Parameters, parameter => Equals(parameter.Value, "A!_%"));
    }

    [Fact]
    public void CompileUpdate_LikeEscape_UsesQueryBackedPredicateContract()
    {
        var command = SqlCoreFacade.CompileDml(
            SqlDocument.ParseDml(
                "UPDATE users SET display_name = 'Ada' WHERE name LIKE 'A!_%' ESCAPE '!'",
                SqlAgentToolType.Postgres),
            SqlAgentToolType.Sqlite,
            new SqlPlanValidationContext("policy-v1"));

        Assert.Contains("UPDATE", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ESCAPE '!'", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(command.Parameters, parameter => Equals(parameter.Value, "A!_%"));
    }

    [Fact]
    public void ParseDml_MySqlNoBackslashEscapes_UsesSameExplicitEscapeGate()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseDml(
                "DELETE FROM users WHERE name LIKE 'A%'",
                SqlAgentToolType.MySQL,
                MySqlProfile("NO_BACKSLASH_ESCAPES")));

        Assert.Contains("NO_BACKSLASH_ESCAPES", error.Message, StringComparison.OrdinalIgnoreCase);

        var parsed = SqlDocument.ParseDml(
            "DELETE FROM users WHERE name LIKE 'A!_%' ESCAPE '!'",
            SqlAgentToolType.MySQL,
            MySqlProfile("NO_BACKSLASH_ESCAPES"));

        Assert.IsType<S.Statement.DeleteStatement>(parsed.Syntax);
    }

    private static CompiledSqlCommand CompileQuery(
        string sql,
        SqlAgentToolType sourceDialect,
        SqlAgentToolType targetProvider) =>
        SqlCoreFacade.CompileQuery(
            SqlDocument.ParseQuery(sql, sourceDialect),
            targetProvider,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());

    private static SqlProviderCapabilityProfile MySqlProfile(params string[] modes) =>
        new(
            SqlAgentToolType.MySQL,
            ServerVersion: new Version(8, 4),
            SessionModes: new HashSet<string>(modes, StringComparer.OrdinalIgnoreCase));
}
