using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public class SqlAstBindingContractTests
{
    [Fact]
    public void Binding_QualifiedColumn_ResolvesAliasAndFacts()
    {
        const string sql = "SELECT o.id FROM sales.orders o";

        var parsed = Parsed(sql);
        var facts = HsSqlCore.Compiler.SqlCoreInspection.GetQueryFacts(parsed);

        Assert.Contains("sales.orders", facts.ReferencedTables);
        Assert.Contains(facts.Aliases, alias =>
            alias.Alias == "o" && alias.Target == "sales.orders");

        var command = Compile(parsed);
        Assert.Contains("orders", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("o", command.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Binding_UnknownQualifier_FailsClosed()
    {
        const string sql = "SELECT x.id FROM users u";

        var error = Assert.Throws<InvalidOperationException>(() =>
            HsSqlCore.Compiler.SqlCoreInspection.GetQueryFacts(Parsed(sql)));

        Assert.Contains(
            "unknown table/alias qualifier",
            error.Message,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Binding_CteReference_IsNotCountedAsPhysicalTable()
    {
        const string sql = "WITH recent AS (SELECT id FROM sales.orders) SELECT r.id FROM recent r";

        var facts = HsSqlCore.Compiler.SqlCoreInspection.GetQueryFacts(Parsed(sql));

        Assert.Contains("sales.orders", facts.ReferencedTables);
        Assert.DoesNotContain("recent", facts.ReferencedTables);
        Assert.True(facts.ContainsCte);
    }

    [Fact]
    public void Binding_CorrelatedSubquery_ResolvesOuterAlias()
    {
        const string sql = "SELECT u.id FROM users u WHERE EXISTS (SELECT o.id FROM orders o WHERE o.user_id = u.id)";

        var parsed = Parsed(sql);
        var facts = HsSqlCore.Compiler.SqlCoreInspection.GetQueryFacts(parsed);

        Assert.Contains("users", facts.ReferencedTables);
        Assert.Contains("orders", facts.ReferencedTables);
        Assert.True(facts.ContainsSubquery);

        var command = Compile(parsed);
        Assert.Contains("user_id", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("u", command.Sql, StringComparison.Ordinal);
        Assert.Contains("o", command.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Binding_CorrelatedSubquery_LocalAliasShadowing_RemainsLocal()
    {
        const string sql = "SELECT u.id FROM users u WHERE EXISTS (SELECT u.id FROM orders u WHERE u.user_id = u.id)";

        var parsed = Parsed(sql);
        var facts = HsSqlCore.Compiler.SqlCoreInspection.GetQueryFacts(parsed);

        Assert.Equal(2, facts.Aliases.Count(alias => alias.Alias == "u"));
        Assert.Equal(
            2,
            facts.Aliases
                .Where(alias => alias.Alias == "u")
                .Select(alias => alias.ScopeId)
                .Distinct()
                .Count());

        _ = Compile(parsed);
    }

    private static SqlDocument Parsed(string sql) =>
        SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres);

    private static CompiledSqlCommand Compile(SqlDocument parsed) =>
        SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("binding-contract-v2"),
            new SqlExecutionPlanPolicy());
}
