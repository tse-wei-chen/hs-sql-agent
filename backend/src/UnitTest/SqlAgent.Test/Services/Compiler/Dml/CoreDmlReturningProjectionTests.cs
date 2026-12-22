using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreDmlReturningProjectionTests
{
    [Fact]
    public void ParseReturning_ClassifiesTargetColumnsAsCanonicalColumnItems()
    {
        var projection = ParseReturning("id, name");

        Assert.Collection(
            projection,
            item => Assert.Equal("id", Assert.Single(Assert.IsType<S.ReturningItem.ReturningColumn>(item).Item1.Parts).Value),
            item => Assert.Equal("name", Assert.Single(Assert.IsType<S.ReturningItem.ReturningColumn>(item).Item1.Parts).Value));
    }

    [Fact]
    public void ParseReturning_ClassifiesLoneWildcardAsDedicatedCanonicalItem()
    {
        var projection = ParseReturning("*");

        Assert.IsType<S.ReturningItem.ReturningWildcard>(Assert.Single(projection));
    }

    [Fact]
    public void ParseReturning_PostgresPreservesWildcardMixedWithExplicitColumns()
    {
        Assert.Collection(ParseReturning("*, id"),
            item => Assert.True(item.IsReturningWildcard),
            item => Assert.True(item.IsReturningColumn));
    }

    private static IEnumerable<S.ReturningItem> ParseReturning(string projection) =>
        Assert.IsType<S.Statement.DeleteStatement>(SqlDocument.ParseDml(
            $"DELETE FROM users WHERE id = 1 RETURNING {projection}", SqlAgentToolType.Postgres).Syntax).Item.Returning;
}
