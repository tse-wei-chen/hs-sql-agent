using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreDmlFirebirdUpsertTests
{
    [Fact]
    public void Parse_FirebirdUpdateOrInsert_ModelsExplicitMatchingAndFullProposedRowUpdate()
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE OR INSERT INTO users (id, name) VALUES (1, 'Alice') MATCHING (id)",
            SqlAgentToolType.Firebird);
        var insert = Assert.IsType<S.Statement.InsertStatement>(parsed.Syntax).Item;
        var conflict = Assert.IsType<S.InsertConflict>(insert.Conflict.Value);

        Assert.True(conflict.Action.IsUpdateProposedValues);
        Assert.Equal(["id"], conflict.TargetColumns.Value.Items.Select(IdentifierText).ToArray());
        Assert.Equal(["id", "name"], Assert.IsType<S.InsertConflictAction.UpdateProposedValues>(conflict.Action).Item.Items.Select(x => IdentifierText(x.Target)).ToArray());
        Assert.Equal(["id", "name"], Assert.IsType<S.InsertConflictAction.UpdateProposedValues>(conflict.Action).Item.Items.Select(x => IdentifierText(Assert.IsType<S.ConflictValue.ConflictProposedColumn>(x.Value).Item)).ToArray());
    }

    [Fact]
    public void Compile_FirebirdSourceToPostgres_CanonicalizesNativeUpdateOrInsert()
    {
        var parsed = SqlDocument.ParseDml(
            "UPDATE OR INSERT INTO users (id, name) VALUES (1, 'Alice') MATCHING (id)",
            SqlAgentToolType.Firebird);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"));

        Assert.Contains("ON CONFLICT (\"id\") DO UPDATE SET", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"id\" = EXCLUDED.\"id\"", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"name\" = EXCLUDED.\"name\"", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_FirebirdTarget_WithPrimaryKeyAssurance_UsesNativeUpdateOrInsertMatching()
    {
        var parsed = SqlDocument.ParseDml(
            "INSERT INTO users (id, name) VALUES (1, 'Alice') " +
            "ON CONFLICT (id) DO UPDATE SET id = excluded.id, name = excluded.name",
            SqlAgentToolType.Postgres);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Firebird,
            new SqlPlanValidationContext("policy-v1"),
            conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null);

        Assert.StartsWith("UPDATE OR INSERT INTO", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("MATCHING (\"id\")", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ON CONFLICT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(command.PlanFingerprint));
    }

    [Fact]
    public void Compile_FirebirdTarget_WithoutPrimaryKeyAssurance_FailsClosed()
    {
        var parsed = FullUpdateParsed();

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed,
                SqlAgentToolType.Firebird,
                new SqlPlanValidationContext("policy-v1")));

        Assert.Contains("primary key", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("assurance", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_FirebirdTarget_ConflictTargetMustEqualCompletePrimaryKey()
    {
        var parsed = FullUpdateParsed();

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed,
                SqlAgentToolType.Firebird,
                new SqlPlanValidationContext("policy-v1"),
                conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["tenant_id", "id"]), policy: null, targetProfile: null));

        Assert.Contains("complete resolved primary key", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_FirebirdTarget_PartialConflictUpdate_FailsClosed()
    {
        var parsed = SqlDocument.ParseDml(
            "INSERT INTO users (id, name) VALUES (1, 'Alice') " +
            "ON CONFLICT (id) DO UPDATE SET name = excluded.name",
            SqlAgentToolType.Postgres);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed,
                SqlAgentToolType.Firebird,
                new SqlPlanValidationContext("policy-v1"),
                conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null));

        Assert.Contains("every supplied INSERT column", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_FirebirdTarget_DoNothing_RemainsFailClosed()
    {
        var parsed = SqlDocument.ParseDml(
            "INSERT INTO users (id, name) VALUES (1, 'Alice') ON CONFLICT (id) DO NOTHING",
            SqlAgentToolType.Postgres);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed,
                SqlAgentToolType.Firebird,
                new SqlPlanValidationContext("policy-v1"),
                conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null));

        Assert.Contains("DO NOTHING", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_FirebirdUpdateOrInsertWithReturning_PreservesClauseOrder()
    {
        var profile = new SqlProviderCapabilityProfile(
            SqlAgentToolType.Firebird,
            ServerVersion: new Version(5, 0));
        var parsed = SqlDocument.ParseDml(
            "UPDATE OR INSERT INTO users (id, name) VALUES (1, 'Alice') MATCHING (id) RETURNING id",
            SqlAgentToolType.Firebird,
            profile);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Firebird,
            new SqlPlanValidationContext("policy-v1"),
            targetProfile: profile,
            conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null);

        var matchingIndex = command.Sql.IndexOf("MATCHING", StringComparison.OrdinalIgnoreCase);
        var returningIndex = command.Sql.IndexOf("RETURNING", StringComparison.OrdinalIgnoreCase);
        Assert.True(matchingIndex > 0);
        Assert.True(returningIndex > matchingIndex);
        Assert.True(command.ReturnsRows);
    }

    [Fact]
    public void Parse_FirebirdUpdateOrInsert_RequiresExplicitMatching()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseDml(
                "UPDATE OR INSERT INTO users (id, name) VALUES (1, 'Alice')",
                SqlAgentToolType.Firebird));

        Assert.Contains("explicit MATCHING", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static SqlDocument FullUpdateParsed() => SqlDocument.ParseDml(
        "INSERT INTO users (id, name) VALUES (1, 'Alice') " +
        "ON CONFLICT (id) DO UPDATE SET id = excluded.id, name = excluded.name",
        SqlAgentToolType.Postgres);

    private static string IdentifierText(S.Identifier identifier) =>
        string.Join('.', identifier.Parts.Select(part => part.Value));
}
