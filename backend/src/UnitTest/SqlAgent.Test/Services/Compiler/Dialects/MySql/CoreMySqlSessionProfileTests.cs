using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreMySqlSessionProfileTests
{
    [Fact]
    public void Compile_MySqlPipesWithoutSourceProfile_RemainsFailClosed()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            CompileQuery(SqlAgentToolType.Postgres, sourceProfile: null));

        Assert.Contains("PIPES_AS_CONCAT", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sql_mode", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_MySqlPipesWithUnrelatedSourceMode_RemainsFailClosed()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            CompileQuery(
                SqlAgentToolType.Postgres,
                sourceProfile: MySqlProfile("ANSI_QUOTES")));

        Assert.Contains("PIPES_AS_CONCAT", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_MySqlPipesWithPipesAsConcat_UsesPortableConcatLowering()
    {
        var postgres = CompileQuery(
            SqlAgentToolType.Postgres,
            sourceProfile: MySqlProfile("PIPES_AS_CONCAT"));
        var mysql = CompileQuery(
            SqlAgentToolType.MySQL,
            sourceProfile: MySqlProfile("PIPES_AS_CONCAT"));

        Assert.Contains("||", postgres.Sql, StringComparison.Ordinal);
        Assert.Contains("CONCAT(", mysql.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" || ", mysql.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_MySqlPipesWithAnsiMode_AlsoEnablesConcatSemantics()
    {
        var command = CompileQuery(
            SqlAgentToolType.MySQL,
            sourceProfile: MySqlProfile("ANSI"));

        Assert.Contains("CONCAT(", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_MySqlPipesAsConcat_UsesSessionSpecificHighPrecedence()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT 1 + 2 || 3 AS value",
            SqlAgentToolType.MySQL,
            MySqlProfile("PIPES_AS_CONCAT"));

        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var plus = Assert.IsType<S.Expr.Binary>(Assert.Single(select.Head.Projection).Expression.Unwrapped);
        Assert.Equal(S.BinaryOperator.Add, plus.Item1);
        var concat = Assert.IsType<S.Expr.Binary>(plus.Item3.Unwrapped);
        Assert.Equal(S.BinaryOperator.Concat, concat.Item1);
        Assert.Equal(2L, Assert.IsType<S.ScalarValue.Integer>(Assert.IsType<S.Expr.Literal>(concat.Item2.Unwrapped).Item).Item);
        Assert.Equal(3L, Assert.IsType<S.ScalarValue.Integer>(Assert.IsType<S.Expr.Literal>(concat.Item3.Unwrapped).Item).Item);
    }

    [Fact]
    public void Parse_MySqlDoubleQuotesWithoutSourceProfile_RemainsFailClosed()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT \"display_name\" FROM users",
                SqlAgentToolType.MySQL));

        Assert.Contains("ANSI_QUOTES", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("source profile", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_MySqlDoubleQuotesWithUnrelatedMode_RemainsFailClosed()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT \"display_name\" FROM users",
                SqlAgentToolType.MySQL,
                MySqlProfile("PIPES_AS_CONCAT")));

        Assert.Contains("ANSI_QUOTES", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("ANSI_QUOTES")]
    [InlineData("ANSI")]
    public void Parse_MySqlAnsiQuotedIdentifier_WithDeclaredMode_PreservesQuoteIntent(string mode)
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT \"display\"\"name\" FROM users",
            SqlAgentToolType.MySQL,
            MySqlProfile(mode));

        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var column = Assert.IsType<S.Expr.Column>(Assert.Single(select.Head.Projection).Expression.Unwrapped);
        var part = Assert.Single(column.Item.Parts);

        Assert.Equal("display\"name", part.Value);
        Assert.True(part.WasQuoted);
    }

    [Fact]
    public void Parse_MySqlAnsiQuotedIdentifier_AllowsBacktickAsIdentifierContent()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT \"display`name\" FROM users",
            SqlAgentToolType.MySQL,
            MySqlProfile("ANSI_QUOTES"));

        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var column = Assert.IsType<S.Expr.Column>(Assert.Single(select.Head.Projection).Expression.Unwrapped);
        var part = Assert.Single(column.Item.Parts);

        Assert.Equal("display`name", part.Value);
        Assert.True(part.WasQuoted);
    }

    [Fact]
    public void Compile_TargetProfileMode_DoesNotAuthorizeSourceSemantics()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            CompileQuery(
                SqlAgentToolType.MySQL,
                targetProfile: MySqlProfile("PIPES_AS_CONCAT"),
                sourceProfile: null));

        Assert.Contains("PIPES_AS_CONCAT", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_SourceProfileProviderMismatch_FailsAtTypedBoundary()
    {
        var sourceProfile = new SqlProviderCapabilityProfile(
            SqlAgentToolType.Oracle,
            ServerVersion: new Version(26, 0));

        var error = Assert.Throws<ArgumentException>(() =>
            SqlDocument.ParseQuery(
                "SELECT first_name || last_name FROM users",
                SqlAgentToolType.MySQL,
                sourceProfile));

        Assert.Contains("Source capability profile", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("declares provider Oracle", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("parser source dialect is MySQL", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_SourceProfileNegativeCompatibility_PreservesArgumentBoundary()
    {
        var sourceProfile = new SqlProviderCapabilityProfile(
            SqlAgentToolType.MySQL,
            CompatibilityLevel: -1);

        var error = Assert.Throws<ArgumentOutOfRangeException>(() =>
            SqlDocument.ParseQuery(
                "SELECT 1",
                SqlAgentToolType.MySQL,
                sourceProfile));

        Assert.Equal("sourceProfile", error.ParamName);
        Assert.Contains(
            "Provider compatibility level must be non-negative",
            error.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_SourceProfileNegativeCompatibility_PreservesCompilationBoundary()
    {
        var error = Assert.Throws<ArgumentOutOfRangeException>(() => SqlDocument.ParseQuery(
            "SELECT 1", SqlAgentToolType.MySQL, new SqlProviderCapabilityProfile(
            SqlAgentToolType.MySQL,
            CompatibilityLevel: -1)));

        Assert.Contains(
            "Provider compatibility level must be non-negative",
            error.Message,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal("sourceProfile", error.ParamName);
    }

    [Fact]
    public void CompileDml_MySqlPipesWithSourceProfile_UsesSameSessionSemantics()
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE users SET display_name = first_name || last_name WHERE id = 7",
            SqlAgentToolType.MySQL,
            MySqlProfile("PIPES_AS_CONCAT"));

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.MySQL,
            new SqlPlanValidationContext("policy-v1"),
            policy: new DmlCompilationPolicy(), targetProfile: null, conflictTargetAssurance: null);

        Assert.Equal(SqlStatementKind.Update, command.Kind);
        Assert.Contains("CONCAT(", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Single(command.Parameters);
        Assert.Equal(7, Convert.ToInt32(command.Parameters[0].Value));
    }

    [Fact]
    public void ParseDml_MySqlAnsiQuotes_UsesSameSessionLexicalContract()
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE \"users\" SET \"display_name\" = 'Ada' WHERE \"id\" = 7",
            SqlAgentToolType.MySQL,
            MySqlProfile("ANSI_QUOTES"));

        Assert.IsType<S.Statement.UpdateStatement>(parsed.Syntax);
    }

    private static CompiledSqlCommand CompileQuery(
        SqlAgentToolType targetProvider,
        SqlProviderCapabilityProfile? targetProfile = null,
        SqlProviderCapabilityProfile? sourceProfile = null)
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT first_name || last_name AS full_name FROM users",
            SqlAgentToolType.MySQL,
            sourceProfile);

        return SqlCoreFacade.CompileQuery(
            parsed,
            targetProvider,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy(),
            targetProfile);
    }

    private static SqlProviderCapabilityProfile MySqlProfile(params string[] modes) =>
        new(
            SqlAgentToolType.MySQL,
            ServerVersion: new Version(8, 4),
            SessionModes: new HashSet<string>(modes, StringComparer.OrdinalIgnoreCase));
}
