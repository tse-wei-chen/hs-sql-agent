using HsSqlCore.Compiler;
using Xunit;

namespace SqlAgent.Test.Services;

public sealed class CoreDmlMergeMilestoneTests
{
    private const string UpdateAndInsert =
        "MERGE INTO inventory AS t " +
        "USING (VALUES (1, 3)) AS s (id, quantity) " +
        "ON t.id = s.id " +
        "WHEN MATCHED THEN UPDATE SET quantity = s.quantity " +
        "WHEN NOT MATCHED THEN INSERT (id, quantity) VALUES (s.id, s.quantity);";

    private static SqlPlanValidationContext StrictNativeMergeContext() =>
        new SqlPlanValidationContext("sqlserver-mergedelete-strict-v1").WithSchemaSnapshot(
            new SqlSchemaSnapshot(SqlAgentToolType.MsSqlServer, "physical-catalog-fixture-v1",
                [new SqlSchemaTable("dbo.inventory", ["id", "quantity"])]));

    [Fact]
    public void StrictSnapshot_SingleExactKeyMatchedDelete_ProvesOnlySourceAndTargetNames()
    {
        const string sql =
            "MERGE INTO dbo.inventory AS t USING (VALUES (7)) AS s (id) " +
            "ON t.id = s.id WHEN MATCHED THEN DELETE;";
        var parsed = SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer);
        var compiled = SqlCoreFacade.CompileDml(
            parsed, SqlAgentToolType.MsSqlServer, StrictNativeMergeContext(),
            conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null);
        Assert.Equal(SqlStatementKind.Merge, compiled.Kind);
        Assert.Contains("WITH (HOLDLOCK)", compiled.Sql, StringComparison.OrdinalIgnoreCase);
        // The virtual fixture proves the key name, not physical UNIQUE or Host execution.
    }

    [Fact]
    public void StrictSnapshot_OneSourceRow_DirectMatchedUpdateWithTwoPayloadColumns()
    {
        const string sql =
            "MERGE INTO dbo.inventory AS t USING (VALUES (7,25,4)) AS s (id,quantity,status) " +
            "ON t.id=s.id WHEN MATCHED THEN UPDATE SET quantity=s.quantity, status=s.status;";
        var context = new SqlPlanValidationContext("g9-native-merge-update-strict").WithSchemaSnapshot(
            new SqlSchemaSnapshot(SqlAgentToolType.MsSqlServer,
                "physical-catalog-fixture-update-v1",
                [new SqlSchemaTable("dbo.inventory", ["id", "quantity", "status"])]));
        var compiled = SqlCoreFacade.CompileDml(
            SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer),
            SqlAgentToolType.MsSqlServer,
            context,
            conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null);
        Assert.Equal(SqlStatementKind.Merge, compiled.Kind);
        Assert.Contains("WITH (HOLDLOCK)", compiled.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHEN MATCHED THEN UPDATE SET", compiled.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new long[] { 7, 25, 4 },
            compiled.Parameters.Select(p => Convert.ToInt64(p.Value)));
    }

    [Theory]
    [InlineData("ON t.id=s.id WHEN MATCHED THEN UPDATE SET quantity=9", "(VALUES (7,9)) AS s (id,quantity)")]
    [InlineData("ON t.id=s.id WHEN MATCHED THEN UPDATE SET id=s.id", "(VALUES (7,9)) AS s (id,quantity)")]
    [InlineData("ON t.id=s.id WHEN MATCHED THEN UPDATE SET quantity=s.id", "(VALUES (7,9)) AS s (id,quantity)")]
    [InlineData("ON t.id=s.id WHEN NOT MATCHED THEN INSERT(id) VALUES(s.id)", "(VALUES (7)) AS s (id)")]
    [InlineData("ON t.id=s.id AND t.quantity=10 WHEN MATCHED THEN DELETE", "(VALUES (7)) AS s (id)")]
    public void StrictSnapshot_UnprovenMergeEffect_IsRejected(
        string matchAndAction, string source)
    {
        var sql = "MERGE INTO dbo.inventory AS t USING " + source + " " +
            matchAndAction + ";";
        var parsed = SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer);
        var ex = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed, SqlAgentToolType.MsSqlServer, StrictNativeMergeContext(),
                conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null));
        Assert.Contains("Strict snapshot", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static SqlPlanValidationContext StrictInsertOnlyMergeContext() =>
        new SqlPlanValidationContext("g9-native-merge-insert-strict").WithSchemaSnapshot(
            new SqlSchemaSnapshot(SqlAgentToolType.MsSqlServer,
                "physical-schema-names-fixture-insert",
                [new SqlSchemaTable("dbo.inventory", ["id", "quantity", "status"])]));

    [Theory]
    [InlineData("USING (VALUES(7,25,4)) AS s(id,quantity,status) ON t.id=s.id WHEN NOT MATCHED THEN INSERT(id,quantity,status) VALUES(s.id,s.quantity,s.status)")]
    [InlineData("USING (VALUES(7,4,25)) AS s(id,status,quantity) ON t.id=s.id WHEN NOT MATCHED THEN INSERT(status,id,quantity) VALUES(s.status,s.id,s.quantity)")]
    public void StrictSnapshot_CompleteNotMatchedInsert_ProvesExactSourceAndTargetNames(string tail)
    {
        var sql = "MERGE INTO dbo.inventory AS t " + tail + ";";
        var compiled = SqlCoreFacade.CompileDml(
            SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer),
            SqlAgentToolType.MsSqlServer,
            StrictInsertOnlyMergeContext(),
            conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null);
        Assert.Equal(SqlStatementKind.Merge, compiled.Kind);
        Assert.Contains("WITH (HOLDLOCK)", compiled.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHEN NOT MATCHED THEN INSERT", compiled.Sql, StringComparison.OrdinalIgnoreCase);
        // Strict Snapshot proves SQL field identity only: physical INT/UNIQUE
        // enforcement and the missing-row approval are independently Host-only.
    }

    [Theory]
    [InlineData("USING (VALUES(7,25)) AS s(id,quantity) ON t.id=s.id WHEN NOT MATCHED THEN INSERT(id,quantity) VALUES(s.id,s.quantity)")]
    [InlineData("USING (VALUES(7,25,4)) AS s(id,quantity,status) ON t.id=s.id WHEN NOT MATCHED THEN INSERT(id,quantity,status) VALUES(s.id,s.status,s.quantity)")]
    [InlineData("USING (VALUES(7,25,4)) AS s(id,quantity,status) ON t.id=s.id WHEN NOT MATCHED THEN INSERT(id,quantity,status) VALUES(s.id,25,s.status)")]
    [InlineData("USING (VALUES(7,25,4)) AS s(id,quantity,status) ON t.id=s.id WHEN MATCHED THEN DELETE WHEN NOT MATCHED THEN INSERT(id,quantity,status) VALUES(s.id,s.quantity,s.status)")]
    [InlineData("USING (VALUES(7,25,4)) AS s(id,quantity,status) ON t.id=s.id AND t.quantity=25 WHEN NOT MATCHED THEN INSERT(id,quantity,status) VALUES(s.id,s.quantity,s.status)")]
    public void StrictSnapshot_IncompleteOrAmbiguousMergeInsert_FailsClosed(string tail)
    {
        var sql = "MERGE INTO dbo.inventory AS t " + tail + ";";
        var ex = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer),
                SqlAgentToolType.MsSqlServer,
                StrictInsertOnlyMergeContext(),
                conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null));
        Assert.Contains("Strict snapshot", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<string> PositiveGrammarCases => new()
    {
        "MERGE INTO inventory AS t USING (VALUES (1, 3)) AS s (id, quantity) ON t.id = s.id WHEN MATCHED THEN UPDATE SET quantity = s.quantity;",
        "MERGE INTO inventory AS t USING (VALUES (1, 3)) AS s (id, quantity) ON t.id = s.id WHEN MATCHED THEN DELETE;",
        "MERGE INTO inventory AS t USING (VALUES (1, 3)) AS s (id, quantity) ON t.id = s.id WHEN NOT MATCHED THEN INSERT (id, quantity) VALUES (s.id, s.quantity);",
        UpdateAndInsert,
        "MERGE INTO inventory AS t USING (VALUES (1, 2, 3)) AS s (tenant_id, id, quantity) ON t.tenant_id = s.tenant_id AND t.id = s.id WHEN MATCHED THEN UPDATE SET quantity = s.quantity WHEN NOT MATCHED THEN INSERT (tenant_id, id, quantity) VALUES (s.tenant_id, s.id, s.quantity);"
    };

    [Theory]
    [MemberData(nameof(PositiveGrammarCases))]
    public void Parse_SqlServerCanonicalMerge_ModelsClosedActions(string sql)
    {
        var parsed = SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer);
        var merge = Assert.IsType<S.Statement.MergeStatement>(parsed.Syntax).Item;

        Assert.False(string.IsNullOrWhiteSpace(IdentifierText(merge.Target)));
        Assert.False(merge.Source.SourceColumns.Items.IsEmpty);
        Assert.Equal(merge.Source.SourceColumns.Items.Length, merge.Source.SourceValues.Items.Length);
        Assert.True(merge.Matched is not null || merge.NotMatched is not null);
    }

    [Fact]
    public void Compile_SqlServerMerge_StreamedSourceAndBothActions_PreserveParameterOrder()
    {
        const string sql = "MERGE INTO inventory AS t "
            + "USING (VALUES (1, 20, 30)) AS s (id, quantity, updated_by) "
            + "ON t.id = s.id "
            + "WHEN MATCHED THEN UPDATE SET quantity = s.quantity, updated_by = s.updated_by "
            + "WHEN NOT MATCHED THEN INSERT (id, quantity, updated_by) "
            + "VALUES (s.id, s.quantity, s.updated_by);";
        var command = SqlCoreFacade.CompileDml(
            SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer),
            SqlAgentToolType.MsSqlServer,
            new SqlPlanValidationContext("streamed-merge-v1"),
            conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null);

        Assert.Equal(SqlStatementKind.Merge, command.Kind);
        Assert.Contains("WHEN MATCHED THEN UPDATE SET", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHEN NOT MATCHED THEN INSERT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new long[] { 1, 20, 30 },
            command.Parameters.Select(p => Convert.ToInt64(p.Value)));
        Assert.EndsWith(";", command.Sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Compile_SqlServerSingleRowMerge_WithPrimaryKeyAssurance_EmitsNativeParameterizedMerge()
    {
        var parsed = SqlDocument.ParseDml(UpdateAndInsert, SqlAgentToolType.MsSqlServer);
        var command = SqlCoreFacade.CompileDml(
            parsed,
            SqlAgentToolType.MsSqlServer,
            new SqlPlanValidationContext("merge-v1"),
            conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null);

        Assert.Equal(SqlStatementKind.Merge, command.Kind);
        Assert.Contains("MERGE INTO", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(" WITH (HOLDLOCK) AS ", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("USING (VALUES (", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHEN MATCHED THEN UPDATE SET", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("WHEN NOT MATCHED THEN INSERT", command.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(";", command.Sql, StringComparison.Ordinal);
        Assert.Equal(2, command.Parameters.Length);
        Assert.DoesNotContain("VALUES (1, 3)", command.Sql, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(command.PlanFingerprint));
    }

    [Fact]
    public void Compile_SqlServerMerge_WithoutTargetKeyAssurance_FailsClosed()
    {
        var parsed = SqlDocument.ParseDml(UpdateAndInsert, SqlAgentToolType.MsSqlServer);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed,
                SqlAgentToolType.MsSqlServer,
                new SqlPlanValidationContext("merge-v1")));

        Assert.Contains("metadata-backed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("key", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_SqlServerMerge_MatchMustCoverCompleteAssuredKey()
    {
        var parsed = SqlDocument.ParseDml(UpdateAndInsert, SqlAgentToolType.MsSqlServer);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed,
                SqlAgentToolType.MsSqlServer,
                new SqlPlanValidationContext("merge-v1"),
                conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["tenant_id", "id"]), policy: null, targetProfile: null));

        Assert.Contains("complete", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("key", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_SqlServerMerge_RichMatchedExpression_RemainsFailClosed()
    {
        const string sql =
            "MERGE INTO inventory AS t USING (VALUES (1, 3)) AS s (id, quantity) " +
            "ON t.id = s.id WHEN MATCHED THEN UPDATE SET quantity = s.quantity + 1;";

        var parsed = SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer);
        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed,
                SqlAgentToolType.MsSqlServer,
                new SqlPlanValidationContext("merge-v1"),
                conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null));

        Assert.Contains("direct columns", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fail-closed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Compile_SqlServerMerge_ToOracle_RemainsNativeOnly()
    {
        var parsed = SqlDocument.ParseDml(UpdateAndInsert, SqlAgentToolType.MsSqlServer);

        var error = Assert.Throws<SqlCompilationException>(() =>
            SqlCoreFacade.CompileDml(
                parsed,
                SqlAgentToolType.Oracle,
                new SqlPlanValidationContext("merge-v1"),
                conflictTargetAssurance: DmlConflictTargetAssurance.FromPrimaryKey(["id"]), policy: null, targetProfile: null));

        Assert.Contains("MERGE", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SQL Server", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fail-closed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    public static TheoryData<string, string> NegativeGrammarCases => new()
    {
        {
            "MERGE INTO inventory AS t USING (VALUES (1, 3)) AS s (id, quantity) ON t.id = s.id WHEN MATCHED THEN DELETE",
            "semicolon"
        },
        {
            "MERGE INTO inventory AS t USING (VALUES (1, 3), (2, 4)) AS s (id, quantity) ON t.id = s.id WHEN MATCHED THEN DELETE;",
            "Expected"
        },
        {
            "MERGE INTO inventory AS t USING (VALUES (1, 3)) AS s (id, quantity) ON t.id = s.id;",
            "WHEN"
        },
        {
            "MERGE INTO inventory AS t USING (VALUES (1, 3)) AS s (id, quantity) ON t.id = s.id WHEN MATCHED THEN DELETE WHEN MATCHED THEN DELETE;",
            "at most one"
        }
    };

    [Theory]
    [MemberData(nameof(NegativeGrammarCases))]
    public void Parse_UnsupportedMergeGrammar_FailsClosed(string sql, string expected)
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseDml(sql, SqlAgentToolType.MsSqlServer));

        Assert.Contains(expected, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Parse_MergeFromOracleSource_RemainsFailClosed()
    {
        var error = Assert.Throws<SqlParseException>(() =>
            SqlDocument.ParseDml(UpdateAndInsert, SqlAgentToolType.Oracle));

        Assert.Contains("SQL Server", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(SqlAgentToolType.Postgres)]
    [InlineData(SqlAgentToolType.MySQL)]
    public void MergeAndMatchedKeywords_RemainContextualIdentifiersOutsideMergeGrammar(
        SqlAgentToolType dialect)
    {
        var parsed = SqlDocument.ParseQuery(
            "SELECT merge AS matched FROM users",
            dialect);

        Assert.IsType<S.Statement.QueryStatement>(parsed.Syntax);
    }

    private static string IdentifierText(S.Identifier identifier) =>
        string.Join('.', identifier.Parts.Select(part => part.Value));
}
