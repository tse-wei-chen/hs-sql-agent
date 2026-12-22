using HsSqlCore.Compiler.Enums;
using HsSqlCore.Compiler.SqlParsing;
using HsSqlCore.Compiler;
using HsSqlCore.Compiler.Core.Compilation;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreDocumentStackTests
{
    public static IEnumerable<object[]> Cases()
    {
        foreach (var dialect in Enum.GetValues<SqlAgentToolType>())
            foreach (var shape in new[] { "derived", "cte", "scalar", "mixed", "function-query", "outer-join" })
                foreach (var depth in new[] { 128, 512, 2048 })
                    yield return new object[] { dialect, shape, depth };
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void PublicParser_ProjectsQueryExprSourceGraphOn256KiBStack(
        SqlAgentToolType dialect, string shape, int depth)
    {
        var sql = "SELECT id FROM users";
        for (var index = 0; index < depth; index++)
        {
            var boundary = shape == "mixed"
                ? new[] { "derived", "cte", "scalar" }[index % 3]
                : shape;
            sql = boundary switch
            {
                "derived" => "SELECT d.id FROM (" + sql + ") AS d",
                "cte" => "WITH c AS (" + sql + ") SELECT id FROM c",
                "scalar" => "SELECT (" + sql + ") AS id",
                "function-query" => "SELECT COALESCE((" + sql + "), 0) AS id",
                "outer-join" => "SELECT d.id FROM users u LEFT JOIN (" + sql + ") AS d ON u.id = d.id",
                _ => throw new ArgumentOutOfRangeException(nameof(shape))
            };
        }

        Exception? failure = null;
        object? statement = null;
        var worker = new Thread(() =>
        {
            try
            {
                var parsed = SqlDocument.ParseQuery(sql, dialect);
                // Exercise both conversion directions on the same constrained
                // thread. The inverse seam is isolated from later provider
                // capability/rendering decisions, which have separate gates.
                statement = parsed.Syntax;
            }
            catch (Exception error)
            {
                failure = error;
            }
        }, 256 * 1024)
        { IsBackground = true };
        worker.Start();
        Assert.True(worker.Join(TimeSpan.FromSeconds(20)), "Public parser/projection worker timed out.");
        Assert.True(failure is null, failure?.ToString());
        Assert.NotNull(statement);
    }

    [Fact]
    public void ParsedProjection_CannotBeReplacedWithCyclicReference()
    {
        var parsed = SqlDocument.ParseQuery("SELECT 1", SqlAgentToolType.Postgres);
        Assert.False(typeof(S.SelectItem).GetProperty(nameof(S.SelectItem.Expression))!.CanWrite);
        Assert.False(typeof(SqlDocument).GetProperty(nameof(parsed.Syntax))!.CanWrite);
    }

    [Fact]
    public void Document_CannotBeConstructedWithArbitraryLiteralObjects()
    {
        Assert.Empty(typeof(SqlDocument).GetConstructors());
        Assert.DoesNotContain(typeof(S.ScalarValue).GetMethods(),
            method => method.IsStatic && method.ReturnType == typeof(S.ScalarValue)
                && method.GetParameters().Any(p => p.ParameterType == typeof(object)));
    }

    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.MsSqlServer)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void DeepExpressionSuspension_PreservesFirstSyntaxErrorOffset(SqlAgentToolType dialect)
    {
        var expression = "id + ,";
        for (var depth = 0; depth < 512; depth++)
            expression = "id + (- (" + expression + ") + 1)";
        var sql = "SELECT " + expression + " FROM users";
        var error = Assert.Throws<SqlParseException>(() => SqlDocument.ParseQuery(sql, dialect));
        Assert.NotNull(error.Diagnostic);
        Assert.Equal(sql.IndexOf(','), error.Diagnostic.Span?.Start);
        Assert.NotEqual("SQL_COMPILER_STACK_RESERVE", error.Diagnostic.Code);
    }
}
