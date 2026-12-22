using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreDmlInsertSelectConflictParserTests
{
    [Fact]
    public void Parse_PostgresInsertSelectConflictDoNothing_ModelsConflict()
    {
        var parsed = SqlDocument.ParseDml(
            "INSERT INTO users (id, name) SELECT id, name FROM staged_users ON CONFLICT (id) DO NOTHING",
            SqlAgentToolType.Postgres);

        var insert = Assert.IsType<S.Statement.InsertStatement>(parsed.Syntax).Item;
        Assert.IsType<S.InsertInput.QuerySource>(insert.Input);
        var conflict = Assert.IsType<S.InsertConflict>(insert.Conflict.Value);
        Assert.Equal(S.InsertConflictAction.DoNothing, conflict.Action);
        Assert.Equal(["id"], conflict.TargetColumns.Value.Items.Select(IdentifierText).ToArray());
    }

    [Fact]
    public void Parse_PostgresInsertSelectJoinOn_DoesNotConfuseJoinPredicateWithConflictClause()
    {
        var parsed = SqlDocument.ParseDml(
            "INSERT INTO users (id, name) SELECT s.id, s.name FROM staged_users s JOIN tenants t ON t.id = s.tenant_id ON CONFLICT (id) DO NOTHING",
            SqlAgentToolType.Postgres);

        var insert = Assert.IsType<S.Statement.InsertStatement>(parsed.Syntax).Item;
        Assert.IsType<S.InsertInput.QuerySource>(insert.Input);
        var conflict = Assert.IsType<S.InsertConflict>(insert.Conflict.Value);
        Assert.Equal(S.InsertConflictAction.DoNothing, conflict.Action);
    }

    [Fact]
    public void Compile_PostgresRawInsertSelectConflictUpdate_WithSourceUniquenessAssurance_IsSupported()
    {
        var parsed = SqlDocument.ParseDml(
            "INSERT INTO users (id, name) SELECT id, name FROM staged_users ON CONFLICT (id) DO UPDATE SET name = excluded.name",
            SqlAgentToolType.Postgres);
        var assurance = new DmlConflictTargetAssurance(System.Collections.Immutable.ImmutableArray<string>.Empty)
            .WithSourceRowsUniqueByInsertColumns(["id"]);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            conflictTargetAssurance: assurance, policy: null, targetProfile: null);

        Assert.Contains("ON CONFLICT (\"id\") DO UPDATE", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"name\" = EXCLUDED.\"name\"", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    private static string IdentifierText(S.Identifier identifier) =>
        string.Join('.', identifier.Parts.Select(part => part.Value));
}
