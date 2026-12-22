using HsSqlCore.Compiler.Core.Compilation;
using HsSqlCore.Compiler.Enums;
using HsSqlCore.Compiler.Models;
using HsSqlCore.Compiler.SqlParsing;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class SqlMutationBatchTests
{
    [Fact]
    public void ParseDmlBatch_TwoDeletes_PreservesOrder()
    {
        var batch = SqlMutationBatch.Parse(
            "DELETE FROM order_details WHERE order_id = 7; DELETE FROM orders WHERE id = 7;",
            SqlAgentToolType.Postgres);

        Assert.Equal(2, batch.Count);
        Assert.IsType<S.Statement.DeleteStatement>(batch.Statements[0].Syntax);
        Assert.IsType<S.Statement.DeleteStatement>(batch.Statements[1].Syntax);
    }

    [Fact]
    public void ParseDmlBatch_SemicolonInsideLiteral_DoesNotSplitStatement()
    {
        var batch = SqlMutationBatch.Parse(
            "UPDATE notes SET body = 'hello;world' WHERE id = 1; DELETE FROM notes WHERE id = 2",
            SqlAgentToolType.Postgres);

        Assert.Equal(2, batch.Count);
        Assert.IsType<S.Statement.UpdateStatement>(batch.Statements[0].Syntax);
        Assert.IsType<S.Statement.DeleteStatement>(batch.Statements[1].Syntax);
    }

    [Fact]
    public void ParseDmlBatch_SemicolonInsideComments_DoesNotCreateEmptyStatement()
    {
        var batch = SqlMutationBatch.Parse(
            "UPDATE users SET active = false WHERE id = 1 /* ; ignored */; -- ; ignored\nDELETE FROM users WHERE id = 2",
            SqlAgentToolType.Postgres);

        Assert.Equal(2, batch.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParseDmlBatch_MySqlAnsiQuotes_RequiresDeclaredMode(bool declared)
    {
        const string sql = "UPDATE \"users\" SET \"display_name\" = 'a;b' WHERE \"id\" = 7; DELETE FROM \"users\" WHERE \"id\" = 8";
        if (!declared)
        {
            var error = Assert.Throws<SqlParseException>(() =>
                SqlMutationBatch.Parse(sql, SqlAgentToolType.MySQL));
            Assert.Contains("ANSI_QUOTES", error.Message, StringComparison.OrdinalIgnoreCase);
            return;
        }

        var profile = new SqlProviderCapabilityProfile(
            SqlAgentToolType.MySQL, ServerVersion: new Version(8, 4),
            SessionModes: new HashSet<string> { "ANSI_QUOTES" });
        var batch = SqlMutationBatch.Parse(sql, SqlAgentToolType.MySQL, profile);
        Assert.Equal(2, batch.Count);
        Assert.IsType<S.Statement.UpdateStatement>(batch.Statements[0].Syntax);
        Assert.IsType<S.Statement.DeleteStatement>(batch.Statements[1].Syntax);
    }

    [Fact]
    public void ParseDmlBatch_ProfileMismatchPrecedesLexicalValidation()
    {
        var profile = new SqlProviderCapabilityProfile(SqlAgentToolType.Oracle);
        var error = Assert.Throws<ArgumentException>(() =>
            SqlMutationBatch.Parse("DELETE FROM \"users\" WHERE id = 7", SqlAgentToolType.MySQL, profile));
        Assert.Equal("sourceProfile", error.ParamName);
        Assert.Contains("parser source dialect is MySQL", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseDmlBatch_MixedSelect_FailsClosed()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlMutationBatch.Parse(
                "DELETE FROM users WHERE id = 1; SELECT * FROM users",
                SqlAgentToolType.Postgres));

        Assert.Contains("ParseDml", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseDmlBatch_TransactionControl_FailsClosed()
    {
        Assert.Throws<SqlParseException>(() =>
            SqlMutationBatch.Parse(
                "BEGIN; DELETE FROM users WHERE id = 1; COMMIT",
                SqlAgentToolType.Postgres));
    }

    [Fact]
    public void ParseDmlBatch_ConsecutiveTerminators_RejectsEmptyStatement()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlMutationBatch.Parse(
                "DELETE FROM users WHERE id = 1;;DELETE FROM users WHERE id = 2",
                SqlAgentToolType.Postgres));

        Assert.Contains("empty statement", error.Message, StringComparison.OrdinalIgnoreCase);
    }
}
