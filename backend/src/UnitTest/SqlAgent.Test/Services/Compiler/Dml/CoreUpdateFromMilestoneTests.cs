using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public class CoreUpdateFromMilestoneTests
{
    [Fact]
    public void ParseUpdateFrom_Postgres_ProducesCanonicalSourceList()
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE inventory SET quantity = quantity + 1 FROM warehouse WHERE inventory.id = warehouse.inventory_id",
            SqlAgentToolType.Postgres);

        var update = Assert.IsType<S.Statement.UpdateStatement>(parsed.Syntax).Item;
        var source = Assert.Single(update.From);
        Assert.Equal("warehouse", Assert.Single(Assert.IsType<S.TableSource.NamedTable>(source).Item1.Parts).Value, ignoreCase: true);
    }

    [Fact]
    public void ParseUpdateFrom_MultiplePostgresSources_PreservesOrder()
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE inventory SET quantity = quantity + 1 FROM warehouse, region WHERE inventory.id = warehouse.inventory_id",
            SqlAgentToolType.Postgres);

        var update = Assert.IsType<S.Statement.UpdateStatement>(parsed.Syntax).Item;
        Assert.Equal(new[] { "warehouse", "region" }, update.From.Select(source => Assert.Single(Assert.IsType<S.TableSource.NamedTable>(source).Item1.Parts).Value).ToArray());
    }

    [Theory]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void ParseUpdateFrom_UnsupportedSourceDialect_FailsClosed(SqlAgentToolType sourceDialect)
    {
        var error = Assert.Throws<SqlParseException>(() => SqlDocument.ParseDml(
            "UPDATE inventory SET quantity = 1 FROM warehouse WHERE inventory.id = warehouse.inventory_id",
            sourceDialect));

        Assert.Contains("dml.update.from", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(sourceDialect.ToString(), error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompileUpdateFrom_Postgres_BindsSourcesAndLowersNativeSyntax()
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE inventory SET quantity = quantity + 1 FROM warehouse WHERE inventory.id = warehouse.inventory_id",
            SqlAgentToolType.Postgres);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"));

        Assert.Equal(SqlStatementKind.Update, command.Kind);
        Assert.Contains("UPDATE", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("FROM", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("warehouse", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1L, Convert.ToInt64(Assert.Single(command.Parameters).Value));
    }

    [Theory]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void CompileUpdateFrom_UnsupportedTarget_RemainsFailClosed(SqlAgentToolType targetProvider)
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE inventory SET quantity = quantity + 1 FROM warehouse WHERE inventory.id = warehouse.inventory_id",
            SqlAgentToolType.Postgres);

        var error = Assert.Throws<SqlCompilationException>(() => SqlCoreFacade.CompileDml(
            parsed,
            targetProvider,
            new SqlPlanValidationContext("policy-v1")));

        Assert.Contains("dml.update.from", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fail-closed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseUpdateFrom_Alias_IsRepresentedAndCompiles()
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE inventory SET quantity = 1 FROM warehouse AS w WHERE inventory.id = w.inventory_id",
            SqlAgentToolType.Postgres);

        var update = Assert.IsType<S.Statement.UpdateStatement>(parsed.Syntax).Item;
        var source = Assert.Single(update.From);
        Assert.Equal("w", Assert.IsType<S.TableSource.NamedTable>(source).Item2?.Value.Value, ignoreCase: true);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"));

        Assert.Contains("\"warehouse\"", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AS \"w\"", command.Sql, StringComparison.OrdinalIgnoreCase);
    }
}
