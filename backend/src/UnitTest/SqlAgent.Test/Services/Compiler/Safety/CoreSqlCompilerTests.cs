using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public class CoreSqlCompilerTests
{
    [Fact]
    public void Compile_BasicQuery_ProducesParameterizedImmutableCommand()
    {
        const string sql = "SELECT u.id FROM users u WHERE u.name = 'alice'";

        var command = Compile(
            sql,
            SqlAgentToolType.Postgres,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext(
                "policy-v1",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "users" }),
            new SqlExecutionPlanPolicy(50));

        Assert.Equal(SqlStatementKind.Select, command.Kind);
        Assert.Equal(SqlAgentToolType.Postgres, command.TargetProvider);
        Assert.DoesNotContain("alice", command.Sql, StringComparison.Ordinal);
        Assert.Contains("@p0", command.Sql, StringComparison.Ordinal);
        Assert.Contains("LIMIT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("alice", command.Parameters[0].Value);
        Assert.Contains(command.Parameters, parameter =>
            parameter.Value is int intValue && intValue == 50
            || parameter.Value is long longValue && longValue == 50L);
        Assert.False(string.IsNullOrWhiteSpace(command.PlanFingerprint));
    }

    [Fact]
    public void Compile_CrossDialectFunction_UsesCanonicalTargetName()
    {
        const string sql = "SELECT LEN(name) FROM users";

        var command = Compile(
            sql,
            SqlAgentToolType.MsSqlServer,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());

        Assert.Contains("LENGTH", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("LEN(", command.Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_FilterAndWindow_ProducesParameterizedPostgresExpression()
    {
        const string sql = "SELECT SUM(amount) FILTER (WHERE status = 'open') OVER (PARTITION BY customer_id ORDER BY created_at ASC ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM orders";

        var command = Compile(
            sql,
            SqlAgentToolType.Postgres,
            SqlAgentToolType.Postgres,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());

        Assert.Contains("FILTER (WHERE", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OVER (PARTITION BY", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ROWS BETWEEN 1 PRECEDING AND CURRENT ROW", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("open", command.Sql, StringComparison.Ordinal);
        Assert.Contains(command.Parameters, parameter => Equals(parameter.Value, "open"));
    }

    [Fact]
    public void Compile_FilterForUnsupportedProvider_FailsClosed()
    {
        const string sql = "SELECT SUM(amount) FILTER (WHERE status = 'open') FROM orders";

        var ex = Assert.Throws<SqlCompilationException>(() =>
            Compile(
                sql,
                SqlAgentToolType.Postgres,
                SqlAgentToolType.MySQL,
                new SqlPlanValidationContext("policy-v1"),
                new SqlExecutionPlanPolicy()));

        Assert.Contains("expression.filter", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.MySQL)]
    [InlineData(SqlAgentToolType.Sqlite)]
    public void Compile_SetOperationWithOuterTail_LowersAtQueryLevel(SqlAgentToolType provider)
    {
        const string sql = "SELECT id FROM active_users UNION SELECT id FROM archived_users ORDER BY id DESC LIMIT 10 OFFSET 5";

        var command = Compile(
            sql,
            provider,
            provider,
            new SqlPlanValidationContext("policy-v1"),
            new SqlExecutionPlanPolicy());

        Assert.Contains("UNION", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LIMIT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OFFSET", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.True(
            command.Sql.LastIndexOf("ORDER BY", StringComparison.OrdinalIgnoreCase) >
            command.Sql.LastIndexOf("UNION", StringComparison.OrdinalIgnoreCase));
        Assert.True(
            command.Sql.LastIndexOf("LIMIT", StringComparison.OrdinalIgnoreCase) >
            command.Sql.LastIndexOf("UNION", StringComparison.OrdinalIgnoreCase));
        Assert.False(string.IsNullOrWhiteSpace(command.PlanFingerprint));
    }

    [Fact]
    public void Compile_WhitelistViolation_CannotReachLowering()
    {
        const string sql = "SELECT id FROM secrets";

        Assert.Throws<UnauthorizedAccessException>(() =>
            Compile(
                sql,
                SqlAgentToolType.Postgres,
                SqlAgentToolType.Postgres,
                new SqlPlanValidationContext(
                    "policy-v1",
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "users" }),
                new SqlExecutionPlanPolicy()));
    }

    private static CompiledSqlCommand Compile(
        string sql,
        SqlAgentToolType sourceDialect,
        SqlAgentToolType targetProvider,
        SqlPlanValidationContext validationContext,
        SqlExecutionPlanPolicy executionPolicy) =>
        SqlCoreFacade.CompileQuery(
            SqlDocument.ParseQuery(sql, sourceDialect),
            targetProvider,
            validationContext,
            executionPolicy);
}
