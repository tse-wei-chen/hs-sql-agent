using Xunit;

namespace SqlAgent.Test.Services;

public class QueryFactsCteVisibilityTests
{
    [Fact]
    public void Bind_LaterCteAlias_IsNotVisibleInsideEarlierCteBody()
    {
        const string sql = "WITH first_cte AS (SELECT * FROM later_cte), later_cte AS (SELECT * FROM physical.source) SELECT * FROM first_cte";

        var facts = BindFacts(sql);

        Assert.Contains("later_cte", facts.ReferencedTables);
        Assert.Contains("physical.source", facts.ReferencedTables);
        Assert.DoesNotContain("first_cte", facts.ReferencedTables);
    }

    [Fact]
    public void Bind_SetOperationBranch_CanSeeEnclosingCtes()
    {
        const string sql = "WITH recent AS (SELECT * FROM sales.orders) SELECT * FROM recent UNION SELECT * FROM recent";

        var facts = BindFacts(sql);

        Assert.Single(facts.ReferencedTables);
        Assert.Contains("sales.orders", facts.ReferencedTables);
        Assert.DoesNotContain("recent", facts.ReferencedTables);
    }

    private static QueryFacts BindFacts(string sql)
    {
        var parsed = SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres);
        return HsSqlCore.Compiler.SqlCoreInspection.GetQueryFacts(parsed);
    }
}
