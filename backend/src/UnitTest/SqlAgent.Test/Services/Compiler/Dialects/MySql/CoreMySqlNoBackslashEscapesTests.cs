using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreMySqlNoBackslashEscapesTests
{
    [Fact]
    public void Parse_BackslashStringWithoutSourceProfile_RemainsFailClosed()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT 'C:\\temp\\file' AS path",
                SqlAgentToolType.MySQL));

        Assert.Contains("NO_BACKSLASH_ESCAPES", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("source profile", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_AnsiMode_DoesNotImplyNoBackslashEscapes()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT 'C:\\temp\\file' AS path",
                SqlAgentToolType.MySQL,
                MySqlProfile("ANSI")));

        Assert.Contains("NO_BACKSLASH_ESCAPES", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_NoBackslashEscapes_PreservesLiteralBackslashesAndDoubledQuote()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT 'C:\\Users\\O''Brien' AS path",
            SqlAgentToolType.MySQL,
            MySqlProfile("NO_BACKSLASH_ESCAPES"));

        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var literal = Assert.IsType<S.Expr.Literal>(Assert.Single(select.Head.Projection).Expression.Unwrapped);

        Assert.Equal("C:\\Users\\O'Brien", Assert.IsType<S.ScalarValue.Text>(literal.Item).Item);
    }

    [Fact]
    public void Parse_NoBackslashEscapes_DoesNotTreatBackslashAsQuoteEscape()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT 'a\\'xyz'",
                SqlAgentToolType.MySQL,
                MySqlProfile("NO_BACKSLASH_ESCAPES")));

        Assert.Contains("Unterminated", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_BacktickIdentifierWithBackslashWithoutMode_RemainsFailClosed()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT `path\\name` FROM users",
                SqlAgentToolType.MySQL));

        Assert.Contains("NO_BACKSLASH_ESCAPES", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("quoted identifiers", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_BacktickIdentifierWithNoBackslashEscapes_PreservesBackslash()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT `path\\name` FROM users",
            SqlAgentToolType.MySQL,
            MySqlProfile("NO_BACKSLASH_ESCAPES"));

        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var column = Assert.IsType<S.Expr.Column>(Assert.Single(select.Head.Projection).Expression.Unwrapped);
        var part = Assert.Single(column.Item.Parts);

        Assert.Equal("path\\name", part.Value);
        Assert.True(part.WasQuoted);
    }

    [Fact]
    public void Parse_AnsiQuotedIdentifierWithBackslash_RequiresBothRelevantModes()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseQuery(
                "SELECT \"path\\name\" FROM users",
                SqlAgentToolType.MySQL,
                MySqlProfile("ANSI_QUOTES")));

        Assert.Contains("NO_BACKSLASH_ESCAPES", error.Message, StringComparison.OrdinalIgnoreCase);

        var parsed = SqlDocument.ParseQuery(
            "SELECT \"path\\name\" FROM users",
            SqlAgentToolType.MySQL,
            MySqlProfile("ANSI_QUOTES", "NO_BACKSLASH_ESCAPES"));
        var select = Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax).Item;
        var column = Assert.IsType<S.Expr.Column>(Assert.Single(select.Head.Projection).Expression.Unwrapped);

        Assert.Equal("path\\name", Assert.Single(column.Item.Parts).Value);
    }

    [Fact]
    public void Parse_NoBackslashEscapesLike_WithoutExplicitEscape_RemainsFailClosed()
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
    public void ParseDml_NoBackslashEscapes_UsesSameLiteralContract()
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE users SET home_path = 'C:\\Users\\Ada' WHERE id = 7",
            SqlAgentToolType.MySQL,
            MySqlProfile("NO_BACKSLASH_ESCAPES"));

        var update = Assert.IsType<S.Statement.UpdateStatement>(parsed.Syntax).Item;
        var assignment = Assert.Single(update.Assignments);
        var literal = Assert.IsType<S.Expr.Literal>(assignment.Value.Unwrapped);

        Assert.Equal("C:\\Users\\Ada", Assert.IsType<S.ScalarValue.Text>(literal.Item).Item);
    }

    private static SqlProviderCapabilityProfile MySqlProfile(params string[] modes) =>
        new(
            SqlAgentToolType.MySQL,
            ServerVersion: new Version(8, 4),
            SessionModes: new HashSet<string>(modes, StringComparer.OrdinalIgnoreCase));
}
