using System.ComponentModel;
using System.Diagnostics;
using Admin.Service.Models;
using Common.Models;
using HsSqlAgent.Server.Models;
using HsSqlAgent.Server.Services;
using ModelContextProtocol.Server;

namespace HsSqlAgent.Server.Tools;

public partial class SqlAgentTool
{
    /// <summary>
    /// Different from ordinary ValidateToolAccess: a missing/empty AllowedTools
    /// list cannot grant a high-risk DDL permission. Both this strict check
    /// and the separate Host feature gate are mandatory.
    /// </summary>
    private DdlActorContext RequireDdlGrant()
    {
        var context = _httpContextAccessor.HttpContext
            ?? throw new UnauthorizedAccessException("DDL requires an authenticated MCP context.");
        if (!context.Items.TryGetValue(McpContextItemKeys.AllowedTools, out var raw)
            || string.IsNullOrWhiteSpace(raw?.ToString())
            || !raw.ToString()!.Split(',',
                    StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Contains(McpBuiltInTools.ExecuteDdlSql, StringComparer.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("DDL requires an explicit execute_ddl_sql access-key grant.");
        if (context.Items[McpContextItemKeys.AccessKeyId] is not int accessKeyId
            || context.Items[McpContextItemKeys.DbManagementId] is not int databaseId
            || string.IsNullOrWhiteSpace(context.Items[McpContextItemKeys.DatabaseName]?.ToString()))
            throw new UnauthorizedAccessException("DDL requires an authenticated access key and target database identity.");
        return new DdlActorContext(
            "mcp-key:" + accessKeyId,
            "db-management:" + databaseId,
            context.Items[McpContextItemKeys.DatabaseName]!.ToString()!.Trim());
    }

    [McpServerTool(UseStructuredContent = true, ReadOnly = false), Description(@"
        Preview or execute allowed SQL DDL. PostgreSQL also supports a separately enabled 2–4 statement atomic batch:
        independent CREATE TABLE or one new CREATE→nullable ADD→optional final INDEX chain;
        other providers remain single-statement.
        With previewOnly=true, inspect live metadata and return a schema diff without changing data.
        With previewOnly=false, execution REQUIRES separately configured DDL approval, fresh physical
        database/schema evidence and a provider-specific proven execution policy. DML approval does not grant
        DDL permission. The tool is disabled and hidden by default. Only PostgreSQL hosts with
        separate destructive opt-in may DROP a proven-empty ordinary table with RESTRICT; all
        other destructive DDL, dynamic SQL and unsupported operations are rejected.
    ")]
    public async Task<McpDdlToolResult> ExecuteDdlSql(
        [Description("One proven DDL statement, or PostgreSQL 16 only: 2–4 independent schema-qualified CREATE TABLE statements, or one new CREATE→nullable ADD→optional final INDEX chain under separate dependent-batch opt-in. PostgreSQL DROP of proven-empty tables requires separate destructive permission; other providers remain single-statement additive DDL.")]
        string sql,
        [Description("True to inspect and preview only, without DDL approval or mutation.")]
        bool previewOnly = true,
        CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        DdlRuntimeResult? outcome = null;
        SqliteDdlRuntimeResult? sqliteOutcome = null;
        SqlServerDdlRuntimeResult? sqlServerOutcome = null;
        FirebirdDdlRuntimeResult? firebirdOutcome = null;
        MySqlDdlRuntimeResult? mySqlOutcome = null;
        OracleDdlRuntimeResult? oracleOutcome = null;
        // This admission token is canceled by either the caller or the
        // distributed lease. Do not equate a canceled in-flight native DDL
        // with proof that the database did nothing.
        var admissionToken = cancellationToken;
        var executionDelegated = false;
        string? providerName = null;
        McpDdlToolResult? hostFailure = null;

        McpDdlToolResult UnconfirmedHostOutcome()
        {
            const string message = "DDL outcome is unconfirmed. Do not retry; reconcile physical schema and approval request.";
            // Make the audit attempt reflect the same uncertainty as MCP.
            outcome = new DdlRuntimeResult(DdlRuntimeStatus.OutcomeUnknown,
                null, message, "ddl.outcome_unknown");
            return new McpDdlToolResult("outcome_unknown", false, providerName,
                null, null, null, null, null, message,
                new McpToolError("ddl.outcome_unknown", message, "DdlExecution"));
        }

        McpDdlToolResult Publish(McpDdlToolResult result)
        {
            // A revoked preview is stale, but once a native COMMIT is
            // confirmed the lease's later revocation cannot undo that fact.
            if (previewOnly)
                admissionToken.ThrowIfCancellationRequested();
            return result;
        }

        try
        {
            var actor = RequireDdlGrant();
            var config = await ResolveSqlConfigAsync();
            if (!CheckProviderAndConnectionString(config, out var providerType))
                throw new UnauthorizedAccessException("DDL provider or connection is unverified.");
            providerName = providerType.ToString();
            var configured = providerType switch
            {
                SqlAgentToolType.Postgres => _postgresDdlRuntime is { Enabled: true },
                SqlAgentToolType.Sqlite => _sqliteDdlRuntime is { Enabled: true },
                SqlAgentToolType.MsSqlServer => _sqlServerDdlRuntime is { Enabled: true },
                SqlAgentToolType.Firebird => _firebirdDdlRuntime is { Enabled: true },
                SqlAgentToolType.MySQL => _mySqlDdlRuntime is { Enabled: true },
                SqlAgentToolType.Oracle => _oracleDdlRuntime is { Enabled: true },
                _ => false
            };
            if (!configured)
                throw new UnauthorizedAccessException("DDL must be explicitly enabled for the target provider.");
            // A durable request audit must succeed BEFORE any possible
            // schema mutation, even if the outcome audit later fails.
            await _auditService.WriteEventAsync(
                "mcp.ddl.requested",
                actor.TargetIdentity,
                "requested",
                new AuditEventContext
                {
                    ToolName = McpBuiltInTools.ExecuteDdlSql,
                    Operation = previewOnly ? "preview" : "execute",
                    DurationMs = watch.ElapsedMilliseconds
                },
                "Independent DDL permission, approval and live schema proof required.",
                cancellationToken);
            var provider = _sqlProviderFactory.GetProvider(providerType);
            await using var lease = await _sqlConcurrencyLimiter.TryAcquireAsync(cancellationToken);
            if (lease is null)
                throw new InvalidOperationException("DDL concurrency limit exceeded.");
            using var leaseCancellation = new SqlExecutionLeaseCancellation(lease, cancellationToken);
            admissionToken = leaseCancellation.Token;
            admissionToken.ThrowIfCancellationRequested();
            executionDelegated = !previewOnly;
            if (providerType == SqlAgentToolType.Sqlite)
            {
                sqliteOutcome = await _sqliteDdlRuntime!.RunAsync(
                    provider, config.ConnectionString, sql, actor,
                    previewOnly, _ddlApprovalProvider, admissionToken);
                return Publish(McpDdlToolResult.FromSqliteRuntime(sqliteOutcome));
            }
            if (providerType == SqlAgentToolType.MsSqlServer)
            {
                sqlServerOutcome = await _sqlServerDdlRuntime!.RunAsync(
                    provider, config.ConnectionString, sql, actor,
                    previewOnly, _ddlApprovalProvider, admissionToken);
                return Publish(McpDdlToolResult.FromSqlServerRuntime(sqlServerOutcome));
            }
            if (providerType == SqlAgentToolType.Firebird)
            {
                firebirdOutcome = await _firebirdDdlRuntime!.RunAsync(
                    provider, config.ConnectionString, sql, actor,
                    previewOnly, _ddlApprovalProvider, admissionToken);
                return Publish(McpDdlToolResult.FromFirebirdRuntime(firebirdOutcome));
            }
            if (providerType == SqlAgentToolType.MySQL)
            {
                mySqlOutcome = await _mySqlDdlRuntime!.RunAsync(
                    provider, config.ConnectionString, sql, actor,
                    previewOnly, _ddlApprovalProvider, admissionToken);
                return Publish(McpDdlToolResult.FromMySqlRuntime(mySqlOutcome));
            }
            if (providerType == SqlAgentToolType.Oracle)
            {
                oracleOutcome = await _oracleDdlRuntime!.RunAsync(
                    provider, config.ConnectionString, sql, actor,
                    previewOnly, _ddlApprovalProvider, admissionToken);
                return Publish(McpDdlToolResult.FromOracleRuntime(oracleOutcome));
            }
            outcome = await _postgresDdlRuntime!.RunAsync(
                provider, config.ConnectionString, sql, actor,
                previewOnly, _ddlApprovalProvider, admissionToken);
            return Publish(McpDdlToolResult.FromRuntime(outcome));
        }
        catch (OperationCanceledException) when (admissionToken.IsCancellationRequested)
        {
            // A provider that unexpectedly leaks cancellation after its
            // execution stage began cannot prove the native outcome here.
            if (executionDelegated)
                return UnconfirmedHostOutcome();
            if (cancellationToken.IsCancellationRequested)
                return hostFailure = new McpDdlToolResult("rejected", false, null, null, null, null,
                    null, null, "DDL request cancelled before execution.",
                    new McpToolError("ddl.cancelled", "DDL request cancelled.", "Approval"));
            return hostFailure = new McpDdlToolResult("rejected", false, null, null, null, null,
                null, null, "DDL lease was revoked before execution.",
                new McpToolError("ddl.lease_revoked_before_execute",
                    "DDL admission expired before execution.", "Admission"));
        }
        catch (UnauthorizedAccessException)
        {
            const string denied = "DDL request denied by Host authorization policy.";
            return hostFailure = new McpDdlToolResult("rejected", false, null, null, null, null,
                null, null, denied, new McpToolError("ddl.permission_denied", denied, "Authorization"));
        }
        catch (Exception)
        {
            if (executionDelegated)
                return UnconfirmedHostOutcome();
            return hostFailure = new McpDdlToolResult("failed", false, null, null, null, null,
                null, null, "DDL Host failed before starting execution.",
                new McpToolError("ddl.host_failed", "DDL Host failed before starting execution.", "Host"));
        }
        finally
        {
            // Persist an audit attempt even for rejected, pending or unknown
            // outcomes. Failure to emit audit must not convert a lost commit
            // response into a false success/failure or trigger a retry.
            try
            {
                await _auditService.WriteEventAsync(
                    "mcp.ddl.attempted",
                    outcome?.BatchPreview is { } batch
                        ? string.Join(",", batch.Before.Select(s => s.SchemaName + "." + s.TableName))
                        : outcome?.Preview?.Before is { } target
                        ? target.SchemaName + "." + target.TableName
                        : sqliteOutcome?.Preview?.Before is { } sqlite
                            ? sqlite.SchemaName + "." + sqlite.TableName
                            : sqlServerOutcome?.Preview?.Before is { } sqlserver
                                ? sqlserver.SchemaName + "." + sqlserver.TableName
                                : firebirdOutcome?.Preview?.Before is { } firebird
                                    ? firebird.TableName
                                    : mySqlOutcome?.Preview?.Before is { } mysql
                                        ? mysql.DatabaseName + "." + mysql.TableName
                                        : oracleOutcome?.Preview?.Before is { } oracle
                                            ? oracle.PdbName + "." + oracle.SchemaName + "." + oracle.TableName : "ddl",
                    hostFailure?.Status ?? (outcome?.Status ?? sqliteOutcome?.Status ?? sqlServerOutcome?.Status
                        ?? firebirdOutcome?.Status ?? mySqlOutcome?.Status ?? oracleOutcome?.Status)?.ToString().ToLowerInvariant() ?? "rejected",
                    new AuditEventContext
                    {
                        ToolName = McpBuiltInTools.ExecuteDdlSql,
                        Operation = outcome?.BatchPreview is not null ? "AtomicCreateTableBatch"
                            : outcome?.Preview?.StaticPreview.Plan.Changes[0].Operation.ToString()
                            ?? sqliteOutcome?.Preview?.StaticPreview.Plan.Changes[0].Operation.ToString()
                            ?? sqlServerOutcome?.Preview?.StaticPreview.Plan.Changes[0].Operation.ToString()
                            ?? firebirdOutcome?.Preview?.StaticPreview.Plan.Changes[0].Operation.ToString()
                            ?? mySqlOutcome?.Preview?.StaticPreview.Plan.Changes[0].Operation.ToString()
                            ?? oracleOutcome?.Preview?.StaticPreview.Plan.Changes[0].Operation.ToString()
                            ?? "denied",
                        DurationMs = watch.ElapsedMilliseconds,
                        Definition = outcome?.BatchPreview?.HumanReadableDiff
                            ?? outcome?.Preview?.HumanReadableDiff ?? sqliteOutcome?.Preview?.HumanReadableDiff
                            ?? sqlServerOutcome?.Preview?.HumanReadableDiff
                            ?? firebirdOutcome?.Preview?.HumanReadableDiff
                            ?? mySqlOutcome?.Preview?.HumanReadableDiff
                            ?? oracleOutcome?.Preview?.HumanReadableDiff,
                        ErrorCategory = hostFailure?.Error?.Code ?? outcome?.ErrorCode ?? sqliteOutcome?.ErrorCode
                            ?? sqlServerOutcome?.ErrorCode ?? firebirdOutcome?.ErrorCode
                            ?? mySqlOutcome?.ErrorCode ?? oracleOutcome?.ErrorCode
                    },
                    hostFailure?.Message ?? outcome?.Message ?? sqliteOutcome?.Message ?? sqlServerOutcome?.Message
                        ?? firebirdOutcome?.Message ?? mySqlOutcome?.Message ?? oracleOutcome?.Message
                        ?? "Denied at DDL Host access boundary.",
                    CancellationToken.None);
            }
            catch (Exception)
            {
                // OutcomeUnknown is deliberately not rewritten or retried.
            }
        }
    }
}
