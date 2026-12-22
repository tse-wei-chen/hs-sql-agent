using Xunit;

namespace SqlAgent.Test.Services;

public class CoreAliasSemanticsTests
{
    [Fact]
    public void ParsedAliases_RecordOriginalSpellingBeforeDialectFolding()
    {
        const string sql = "SELECT id AS DisplayName FROM users UserScope";

        var select = Assert.IsType<S.Statement.QueryStatement>(SqlDocument.ParseQuery(sql, SqlAgentToolType.Postgres).Syntax).Item.Head;
        var sourceAlias = Assert.IsType<S.TableSource.NamedTable>(select.From.Value).Item2?.Value;
        var projectionAlias = Assert.Single(select.Projection).Alias?.Value;

        Assert.NotNull(sourceAlias);
        Assert.Equal("UserScope", sourceAlias.Value);
        Assert.False(sourceAlias.WasQuoted);
        Assert.False(sourceAlias.PreserveSpelling);

        Assert.NotNull(projectionAlias);
        Assert.Equal("DisplayName", projectionAlias.Value);
        Assert.False(projectionAlias.WasQuoted);
        Assert.False(projectionAlias.PreserveSpelling);
    }
}
