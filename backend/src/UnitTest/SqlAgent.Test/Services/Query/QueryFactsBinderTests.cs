using Xunit;

namespace SqlAgent.Test.Services;

public class QueryFactsBinderTests
{
    [Fact]
    public void Bind_CollectsPhysicalTablesAcrossCteJoinAndSubquery()
    {
        const string sql = "WITH recent AS (SELECT * FROM sales.orders) SELECT * FROM recent r CROSS JOIN crm.customers c CROSS JOIN (SELECT * FROM audit.events) x";

        var facts = BindFacts(sql);

        Assert.Equal(3, facts.ReferencedTables.Count);
        Assert.Contains("sales.orders", facts.ReferencedTables);
        Assert.Contains("crm.customers", facts.ReferencedTables);
        Assert.Contains("audit.events", facts.ReferencedTables);
        Assert.DoesNotContain("recent", facts.ReferencedTables);
        Assert.True(facts.ContainsCte);
        Assert.True(facts.ContainsSubquery);
        Assert.Contains(facts.Aliases, a => a.Alias == "c" && a.Target == "crm.customers");
        Assert.Contains(facts.Aliases, a => a.Alias == "x" && a.Target == "<subquery>");
    }

    [Fact]
    public void Bind_CollectsWhereSubqueryPhysicalTable()
    {
        const string sql = "SELECT * FROM users WHERE EXISTS (SELECT * FROM permissions)";

        var facts = BindFacts(sql);

        Assert.Contains("users", facts.ReferencedTables);
        Assert.Contains("permissions", facts.ReferencedTables);
        Assert.True(facts.ContainsSubquery);
    }

    [Fact]
    public void Bind_DuplicateAliasInSameScope_FailsClosed()
    {
        const string sql = "SELECT * FROM users x CROSS JOIN orders x";

        var ex = Assert.Throws<InvalidOperationException>(() => BindFacts(sql));

        Assert.Contains("Duplicate table alias", ex.Message);
    }

    [Fact]
    public void Bind_SameAliasInNestedScope_IsAllowed()
    {
        const string sql = "SELECT * FROM users x WHERE EXISTS (SELECT * FROM orders x)";

        var facts = BindFacts(sql);

        Assert.Equal(2, facts.Aliases.Count(a => a.Alias == "x"));
        Assert.Equal(2, facts.Aliases.Where(a => a.Alias == "x").Select(a => a.ScopeId).Distinct().Count());
    }

    private static QueryFacts BindFacts(string sql)
    {
        var parsed = SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres);
        return HsSqlCore.Compiler.SqlCoreInspection.GetQueryFacts(parsed);
    }
}
