using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public class CoreDeleteUsingMilestoneTests
{
    [Fact]
    public void ParseDeleteUsing_Postgres_ProducesCanonicalSourceList()
    {
        var parsed = SqlDocument.ParseDml(
            "DELETE FROM inventory USING warehouse, region WHERE inventory.id = warehouse.inventory_id",
            SqlAgentToolType.Postgres);

        var delete = Assert.IsType<S.Statement.DeleteStatement>(parsed.Syntax).Item;
        Assert.Equal(
            new[] { "warehouse", "region" },
            delete.Using.Select(source => Assert.Single(Assert.IsType<S.TableSource.NamedTable>(source).Item1.Parts).Value).ToArray());
    }

    [Fact]
    public void BindDeleteUsing_IncludesTargetAndUsingSourcesInAuthorizationFacts()
    {
        var parsed = SqlDocument.ParseDml(
            "DELETE FROM inventory USING warehouse WHERE inventory.id = warehouse.inventory_id",
            SqlAgentToolType.Postgres);

        var facts = HsSqlCore.Compiler.SqlCoreInspection.GetQueryFacts(parsed);

        Assert.Contains(facts.ReferencedTables, table => table.Equals("inventory", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(facts.ReferencedTables, table => table.Equals("warehouse", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void CompileDeleteUsing_Postgres_BindsSourcesAndLowersNativeSyntax()
    {
        var parsed = SqlDocument.ParseDml(
            "DELETE FROM inventory USING warehouse WHERE inventory.id = warehouse.inventory_id AND warehouse.region_id = 7",
            SqlAgentToolType.Postgres);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"));

        Assert.Equal(SqlStatementKind.Delete, command.Kind);
        Assert.Contains("DELETE FROM", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("USING", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("warehouse", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(7L, Convert.ToInt64(Assert.Single(command.Parameters).Value));
    }

    [Theory]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Oracle)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void CompileDeleteUsing_UnprovenTarget_RemainsFailClosed(SqlAgentToolType targetProvider)
    {
        var parsed = SqlDocument.ParseDml(
            "DELETE FROM inventory USING warehouse WHERE inventory.id = warehouse.inventory_id",
            SqlAgentToolType.Postgres);

        var error = Assert.Throws<SqlCompilationException>(() => SqlCoreFacade.CompileDml(
            parsed,
            targetProvider,
            new SqlPlanValidationContext("policy-v1")));

        Assert.Contains("dml.delete.using", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.MsSqlServer)]
    [InlineData(SqlAgentToolType.Sqlite)]
    [InlineData(SqlAgentToolType.Firebird)]
    public void ParseDeleteUsing_WrongSourceSpelling_FailsClosed(SqlAgentToolType sourceDialect)
    {
        var error = Assert.Throws<SqlParseException>(() => SqlDocument.ParseDml(
            "DELETE FROM inventory USING warehouse WHERE inventory.id = warehouse.inventory_id",
            sourceDialect));

        Assert.Contains("USING", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PostgreSQL", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CompileDeleteUsing_WithoutWhere_StillDeniedByMutationPolicy()
    {
        var parsed = SqlDocument.ParseDml(
            "DELETE FROM inventory USING warehouse",
            SqlAgentToolType.Postgres);

        var error = Assert.Throws<UnauthorizedAccessException>(() => SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1")));

        Assert.Contains("without WHERE", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParseDeleteUsing_Alias_IsRepresentedAndCompiles()
    {
        var parsed = SqlDocument.ParseDml(
            "DELETE FROM inventory USING warehouse AS w WHERE inventory.id = w.inventory_id",
            SqlAgentToolType.Postgres);

        var delete = Assert.IsType<S.Statement.DeleteStatement>(parsed.Syntax).Item;
        var source = Assert.Single(delete.Using);
        Assert.Equal("w", Assert.IsType<S.TableSource.NamedTable>(source).Item2?.Value.Value, ignoreCase: true);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"));

        Assert.Contains("\"warehouse\"", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AS \"w\"", command.Sql, StringComparison.OrdinalIgnoreCase);
    }
}
