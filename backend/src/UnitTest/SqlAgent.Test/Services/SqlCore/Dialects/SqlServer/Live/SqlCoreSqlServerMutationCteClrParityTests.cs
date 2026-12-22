using System.Collections.Immutable;
using HsSqlCore.Compiler;
using HsSqlCore.Compiler.Core.Compilation;
using HsSqlCore.Compiler.Core.Pipeline;
using HsSqlCore.Compiler.Enums;
using Xunit;

namespace SqlAgent.Test.Services;

/// <summary>
/// SQL Server CTE-prefixed mutations are public CLR statements, not just
/// internal F# AST nodes. No constructor, conversion, or target rewrite may
/// silently erase read-only CTE definitions before authorization.
/// </summary>
public sealed class SqlCoreSqlServerMutationCteClrParityTests
{
    private static SqlProviderCapabilityProfile Profile() =>
        new(SqlAgentToolType.MsSqlServer, new Version(16, 0));

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void PublicClrMutationPreservesCtesAndMatchesNativeTypedCompilation(bool update, bool chain)
    {
        var with = chain
            ? "WITH seed AS (SELECT 7 AS id), picked(id) AS (SELECT id FROM seed) "
            : "WITH picked AS (SELECT 7 AS id) ";
        var sql = with + (update
            ? "UPDATE users SET label = 'changed' FROM picked WHERE users.id = picked.id"
            : "DELETE FROM users FROM picked WHERE users.id = picked.id");

        var parsed = SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer, Profile());
        var ctes = parsed.Syntax switch
        {
            S.Statement.UpdateStatement item => item.Item.Ctes,
            S.Statement.DeleteStatement item => item.Item.Ctes,
            _ => throw new Xunit.Sdk.XunitException("CTE mutation did not return a public CLR DML AST.")
        };
        Assert.Equal(chain ? 2 : 1, ctes.Length);
        Assert.Equal("picked", ctes[^1].Name.Value);
        Assert.NotNull(ctes[^1].Query);
        Assert.All(ctes, cte => Assert.False(cte.RecursiveScope));

        var validation = new SqlPlanValidationContext("sqlserver-clr-cte-parity",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "users" });
        var direct = SqlCoreFacade.CompileDml(sql,
            SqlAgentToolType.MsSqlServer, SqlAgentToolType.MsSqlServer,
            validation, new DmlCompilationPolicy(), Profile(), Profile(),
            new DmlConflictTargetAssurance(ImmutableArray<string>.Empty));
        var converted = SqlCoreFacade.CompileDml(parsed,
            SqlAgentToolType.MsSqlServer, validation, new DmlCompilationPolicy(),
            Profile(), conflictTargetAssurance: null);
        Assert.Equal(update ? SqlStatementKind.Update : SqlStatementKind.Delete, converted.Kind);
        Assert.Equal(direct.Sql, converted.Sql);
        Assert.Equal(direct.Parameters.Select(p => p.Value),
            converted.Parameters.Select(p => p.Value));
        Assert.StartsWith("WITH ", converted.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PublicClrCteWithPhysicalScanDoesNotInheritSingletonAuthorization(bool update)
    {
        var sql = "WITH picked AS (SELECT id FROM private_source) " +
            (update
                ? "UPDATE users SET label = 'changed' FROM picked WHERE users.id = picked.id"
                : "DELETE FROM users FROM picked WHERE users.id = picked.id");
        var parsed = SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer, Profile());
        var validation = new SqlPlanValidationContext("sqlserver-clr-cte-physical-negative",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "users", "private_source" });
        Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(parsed, SqlAgentToolType.MsSqlServer,
                validation, new DmlCompilationPolicy(), Profile(),
                conflictTargetAssurance: null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConstructedClrCteCannotMasqueradeAsPhysicalWriteTarget(bool update)
    {
        var sql = "WITH picked AS (SELECT 7 AS id) " +
            (update
                ? "UPDATE users SET label = 1 FROM picked WHERE users.id = picked.id"
                : "DELETE FROM users FROM picked WHERE users.id = picked.id");
        var parsed = SqlDocument.ParseDml(
            sql, SqlAgentToolType.MsSqlServer, Profile());
        parsed = parsed.WithMutationTarget("picked");
        Assert.Null(parsed.SourceText);
        var ctx = new SqlPlanValidationContext("sqlserver-cte-forged-target",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "picked", "users" });
        Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(parsed,
                SqlAgentToolType.MsSqlServer, ctx,
                new DmlCompilationPolicy(), Profile(),
                conflictTargetAssurance: null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PublicClrCteRequiresSqlServer2005OrLater(bool update)
    {
        var sql = "WITH picked AS (SELECT 7 AS id) " +
            (update
                ? "UPDATE users SET label = 1 FROM picked WHERE users.id = picked.id"
                : "DELETE FROM users FROM picked WHERE users.id = picked.id");
        var old = new SqlProviderCapabilityProfile(SqlAgentToolType.MsSqlServer, new Version(8, 0));
        Assert.ThrowsAny<Exception>(() =>
            SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer, old));
    }
}
