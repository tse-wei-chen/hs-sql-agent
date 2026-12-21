using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreAggregateModifierTraversalTests
{
    [Fact]
    public void Compile_MySqlSourceProfile_RewritesConcatInsideAggregateOrdering()
    {
        var sourceProfile = MySqlProfile("PIPES_AS_CONCAT");
        var parsed = SqlDocument.ParseQuery(
            "SELECT GROUP_CONCAT(name ORDER BY first_name || last_name) FROM users",
            SqlAgentToolType.MySQL,
            sourceProfile);

        var command = SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.MySQL,
            new SqlPlanValidationContext("aggregate-traversal-v1"),
            new SqlExecutionPlanPolicy());

        Assert.Contains("GROUP_CONCAT(", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY CONCAT(", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" || ", command.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_SqlServer14Target_RewritesConcatInsideAggregateOrdering()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT STRING_AGG(name, ',' ORDER BY first_name || last_name) FROM users",
            SqlAgentToolType.Postgres);

        var command = SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.MsSqlServer,
            new SqlPlanValidationContext("aggregate-traversal-v1"),
            new SqlExecutionPlanPolicy(),
            SqlServerProfile(14, 140));

        Assert.Contains("WITHIN GROUP", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(" + ", command.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain(" || ", command.Sql, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ASC NULLS FIRST", false)]
    [InlineData("ASC NULLS LAST", true)]
    public void Compile_MySqlTarget_RewritesNullOrderingInsideAggregateOrdering(
        string ordering,
        bool expectsNullRank)
    {
        var parsed = SqlDocument.ParseQuery(
            $"SELECT STRING_AGG(name, ',' ORDER BY created_at {ordering}) FROM users",
            SqlAgentToolType.Postgres);

        var command = SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.MySQL,
            new SqlPlanValidationContext("aggregate-traversal-v1"),
            new SqlExecutionPlanPolicy());

        Assert.DoesNotContain("NULLS FIRST", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NULLS LAST", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            expectsNullRank,
            command.Sql.Contains("CASE", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(64)]
    public void Compile_DeepAggregateOrdering_PreservesColumnProofAndLowering(int depth)
    {
        var orderingExpression =
            string.Concat(Enumerable.Repeat("LOWER(", depth)) +
            "first_name" + new string(')', depth);
        var parsed = SqlDocument.ParseQuery(
            "SELECT STRING_AGG(name, ',' ORDER BY " + orderingExpression + ") FROM users",
            SqlAgentToolType.Postgres);

        var command = SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.MsSqlServer,
            new SqlPlanValidationContext("aggregate-iterative-depth-v1"),
            new SqlExecutionPlanPolicy(),
            SqlServerProfile(14, 140));

        Assert.Contains("WITHIN GROUP", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LOWER(", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" || ", command.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_AggregateOrderingScalarCte_FailsClosedOnSqlServer()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT STRING_AGG(name, ',' ORDER BY (WITH recent(id) AS (SELECT id FROM archived) SELECT MAX(id) FROM recent)) FROM users", SqlAgentToolType.Postgres);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileQuery(
                parsed,
                SqlAgentToolType.MsSqlServer,
                new SqlPlanValidationContext("aggregate-traversal-v1"),
                new SqlExecutionPlanPolicy(),
                SqlServerProfile(14, 140)));

        Assert.Contains("select.cte_scope", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("scalar/EXISTS", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_AggregateOrderingScalarCte_CanonicalizesColumnAliasesOnPostgres()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT STRING_AGG(name, ',' ORDER BY (WITH recent(id) AS (SELECT id FROM archived) SELECT MAX(id) FROM recent)) FROM users", SqlAgentToolType.Postgres);

        var command = SqlCoreFacade.CompileQuery(
            parsed,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("aggregate-traversal-v1"),
            new SqlExecutionPlanPolicy());

        Assert.Contains("WITH ", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(" AS ", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("recent(id)", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_NoFromAggregateOrderingColumn_FailsAtCoreBoundary()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileQuery(
                SqlDocument.ParseQuery(
                    "SELECT STRING_AGG('x', ',' ORDER BY missing_column)",
                    SqlAgentToolType.Postgres),
                SqlAgentToolType.Postgres,
                new SqlPlanValidationContext("aggregate-traversal-v1"),
                new SqlExecutionPlanPolicy()));

        Assert.Contains("missing_column", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("requires a FROM source", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_AggregateOrderingScalarSubquery_ValidatesNestedNoFromReferences()
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT STRING_AGG(name, ',' ORDER BY (SELECT *)) FROM users", SqlAgentToolType.Postgres);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileQuery(
                parsed,
                SqlAgentToolType.Postgres,
                new SqlPlanValidationContext("aggregate-traversal-v1"),
                new SqlExecutionPlanPolicy()));

        Assert.Contains("requires a FROM source", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_NestedAggregateInsideAggregateOrdering_FailsSemanticValidation()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileQuery(
                SqlDocument.ParseQuery(
                    "SELECT STRING_AGG(name, ',' ORDER BY SUM(score)) FROM users",
                    SqlAgentToolType.Postgres),
                SqlAgentToolType.Postgres,
                new SqlPlanValidationContext("aggregate-traversal-v1"),
                new SqlExecutionPlanPolicy()));

        Assert.Contains("cannot be nested", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SUM", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_InsertValuesAggregateOrdering_FailsBeforeNativeRendering()
    {
        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                SqlDocument.ParseDml(
                    "INSERT INTO audit_log (summary) VALUES " +
                    "(STRING_AGG('x', ',' ORDER BY source_column))",
                    SqlAgentToolType.Postgres),
                SqlAgentToolType.Postgres,
                new SqlPlanValidationContext("aggregate-traversal-v1"),
                policy: new DmlCompilationPolicy(), targetProfile: null, conflictTargetAssurance: null));

        Assert.Contains("Aggregate function", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not allowed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static SqlProviderCapabilityProfile MySqlProfile(params string[] modes) =>
        new(
            SqlAgentToolType.MySQL,
            new Version(8, 4),
            new HashSet<string>(modes, StringComparer.OrdinalIgnoreCase));

    private static SqlProviderCapabilityProfile SqlServerProfile(
        int major,
        int compatibility) =>
        new(
            SqlAgentToolType.MsSqlServer,
            new Version(major, 0),
            compatibility);
}
