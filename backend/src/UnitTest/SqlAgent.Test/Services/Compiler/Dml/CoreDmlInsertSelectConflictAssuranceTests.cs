using HsSqlCore.Compiler;
using System.Collections.Immutable;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreDmlInsertSelectConflictAssuranceTests
{
    [Fact]
    public void Compile_PostgresInsertSelectConflictUpdate_WithExactSourceUniquenessAssurance_IsSupported()
    {
        var parsed = BuildInsertSelectConflictUpdate();
        var assurance = new DmlConflictTargetAssurance(ImmutableArray<string>.Empty)
            .WithSourceRowsUniqueByInsertColumns(["id"]);

        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            conflictTargetAssurance: assurance, policy: null, targetProfile: null);

        Assert.Contains("SELECT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ON CONFLICT (\"id\") DO UPDATE", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"name\" = EXCLUDED.\"name\"", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(command.PlanFingerprint));
    }

    [Fact]
    public void Compile_PostgresInsertSelectConflictUpdate_WithMismatchedSourceUniquenessAssurance_FailsClosed()
    {
        var parsed = BuildInsertSelectConflictUpdate();
        var assurance = new DmlConflictTargetAssurance(ImmutableArray<string>.Empty)
            .WithSourceRowsUniqueByInsertColumns(["name"]);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed,
                SqlAgentToolType.Postgres,
                new SqlPlanValidationContext("policy-v1"),
                conflictTargetAssurance: assurance, policy: null, targetProfile: null));

        Assert.Contains("match", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("conflict target", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static SqlDocument BuildInsertSelectConflictUpdate()
    {
        var parsed = SqlDocument.ParseDml(
            "INSERT INTO users (id, name) SELECT id, name FROM staged_users ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name",
            SqlAgentToolType.Postgres);
        return parsed;
    }


}
