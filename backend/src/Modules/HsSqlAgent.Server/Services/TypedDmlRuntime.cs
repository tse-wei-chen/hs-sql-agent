using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Admin.Service.Models;
using HsSqlCore.Compiler.SqlParsing;
using SqlAgent.Service.Core.Execution;

namespace HsSqlAgent.Server.Services;

/// <summary>
/// Server-side typed DML boundary. Single-statement and multi-statement entry points share the same
/// immutable per-statement plans. A multi-statement approval additionally binds statement order and
/// preview evidence into a one-time transaction challenge and commits all mutations atomically.
/// </summary>
public sealed class TypedDmlRuntime(
    TimeProvider? timeProvider = null,
    IDmlApprovalChallengeStore? challengeStore = null,
    IDmlPreviewTransactionFactory? previewTransactionFactory = null,
    ISqlCompileEvidenceObserver? compileEvidenceObserver = null,
    IDmlSchemaSnapshotFreshnessVerifier? schemaFreshnessVerifier = null,
    IDmlSchemaSnapshotSource? schemaSnapshotSource = null,
    IDmlTargetCommitWitness? targetCommitWitness = null,
    IDmlTargetExecutionFence? targetExecutionFence = null)
{
    private const int MaxStatementsPerTransaction = 16;
    // Direct approval sessions stay on the same process; durable recovery re-previews.
    // A process-secret HMAC avoids exposing a guessable raw connection-string hash.
    private static readonly byte[] PreviewConnectionBindingKey = RandomNumberGenerator.GetBytes(32);
    private static readonly IDmlPreviewTransactionFactory DriverNeutralPreviewTransactions =
        new ProviderDmlPreviewTransactionFactory();

    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly IDmlApprovalChallengeStore _challengeStore =
        challengeStore ?? new InMemoryDmlApprovalChallengeStore(timeProvider);
    private readonly IDmlPreviewTransactionFactory? _previewTransactionFactory = previewTransactionFactory;
    private readonly ISqlCompileEvidenceObserver? _compileEvidenceObserver = compileEvidenceObserver;
    private readonly IDmlSchemaSnapshotFreshnessVerifier? _schemaFreshnessVerifier = schemaFreshnessVerifier;
    private readonly IDmlSchemaSnapshotSource? _schemaSnapshotSource = schemaSnapshotSource;
    private readonly IDmlTargetCommitWitness? _targetCommitWitness = targetCommitWitness;
    private readonly IDmlTargetExecutionFence? _targetExecutionFence = targetExecutionFence;

    internal bool HasTargetCommitWitness => _targetCommitWitness is not null;
    internal bool HasTargetExecutionFence => _targetExecutionFence is not null;

    public async Task<SqlDocument> ParseDmlWithVerifiedRuntimeProfileAsync(
        ISqlProvider provider,
        string connectionString,
        string sql,
        SqlAgentToolType sourceDialect,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        await using var verificationConnection = provider.Connections.Create(connectionString);
        await verificationConnection.OpenAsync(cancellationToken);
        var verifiedProfile = RuntimeServerProfileVerifier.Capture(provider.Type, verificationConnection);

        return sourceDialect == provider.Type
            ? SqlDocument.ParseDml(sql, sourceDialect, verifiedProfile.TargetProfile)
            : SqlDocument.ParseDml(sql, sourceDialect);
    }

    public async Task<SqlMutationBatch> ParseDmlBatchWithVerifiedRuntimeProfileAsync(
        ISqlProvider provider,
        string connectionString,
        string sql,
        SqlAgentToolType sourceDialect,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        await using var verificationConnection = provider.Connections.Create(connectionString);
        await verificationConnection.OpenAsync(cancellationToken);
        var verifiedProfile = RuntimeServerProfileVerifier.Capture(provider.Type, verificationConnection);

        return sourceDialect == provider.Type
            ? SqlMutationBatch.Parse(sql, sourceDialect, verifiedProfile.TargetProfile)
            : SqlMutationBatch.Parse(sql, sourceDialect);
    }

    /// <summary>
    /// Runtime-profile verification opens a physical connection. Budget that
    /// connection separately from the preview and commit leases: the lease is
    /// released before asynchronous approval/provider wait time begins.
    /// </summary>
    internal async Task<SqlMutationBatch> ParseDmlBatchWithVerifiedRuntimeProfileUnderLeaseAsync(
        ISqlProvider provider,
        string connectionString,
        string sql,
        SqlAgentToolType sourceDialect,
        ISqlExecutionConcurrencyLimiter concurrencyLimiter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(concurrencyLimiter);
        await using var lease = await concurrencyLimiter.TryAcquireAsync(cancellationToken);
        if (lease is null)
            throw new InvalidOperationException("Server busy: maximum concurrent SQL operations reached.");
        // Runtime-profile discovery performs physical I/O. An expired Redis
        // admission must not authorize that I/O or return a verified plan.
        using var leaseCancellation = new SqlExecutionLeaseCancellation(lease, cancellationToken);
        leaseCancellation.Token.ThrowIfCancellationRequested();
        var parsed = await ParseDmlBatchWithVerifiedRuntimeProfileAsync(
            provider, connectionString, sql, sourceDialect, leaseCancellation.Token);
        // A provider may ignore cancellation and return after revocation.
        leaseCancellation.Token.ThrowIfCancellationRequested();
        return parsed;
    }

    // An inspection is read-only and cannot leave a consumable challenge in
    // the host's approval store. Reuse the configured proof dependencies and
    // clock, but keep the existing preview algorithm's challenges local.
    internal async Task<TypedDmlTransactionApprovalSession> PreviewForInspectionAsync(
        ISqlProvider provider,
        string connectionString,
        string sql,
        SqlAgentToolType sourceDialect,
        SecurityPolicyModel policy,
        DmlApprovalExecutionContext approvalContext,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var inspection = new TypedDmlRuntime(
            _timeProvider,
            previewTransactionFactory: _previewTransactionFactory,
            compileEvidenceObserver: _compileEvidenceObserver,
            schemaFreshnessVerifier: _schemaFreshnessVerifier,
            schemaSnapshotSource: _schemaSnapshotSource);
        var parsedBatch = await inspection.ParseDmlBatchWithVerifiedRuntimeProfileAsync(
            provider, connectionString, sql, sourceDialect, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var statement in parsedBatch.Statements)
            EnsureSupportedStatement(statement.Syntax);

        return await inspection.PreviewTransactionAsync(
            provider, connectionString, parsedBatch, policy, allowedTables: null,
            approvalContext, cancellationToken);
    }

    public async Task<TypedDmlApprovalSession> PreviewAsync(
        ISqlProvider provider,
        string connectionString,
        SqlDocument parsedMutation,
        SecurityPolicyModel policy,
        IReadOnlySet<string>? allowedTables,
        DmlApprovalExecutionContext approvalContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(parsedMutation);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        EnsureSupportedStatement(parsedMutation.Syntax);
        if (parsedMutation.Syntax is S.Statement.MergeStatement
            && (parsedMutation.SourceDialect != SqlAgentToolType.MsSqlServer
                || provider.Type != SqlAgentToolType.MsSqlServer
                || provider.GetType() != typeof(HsSqlAgent.Provider.SqlServer.MsSqlServerProvider)
                || _schemaSnapshotSource is not NativeDmlSchemaSnapshotService
                || _schemaFreshnessVerifier is not NativeDmlSchemaSnapshotService))
            throw new NotSupportedException(
                "SQL Server MERGE Host approval requires the exact built-in SQL Server provider, physical schema capture and commit-time freshness verification.");
        if (parsedMutation.Syntax is S.Statement.InsertStatement { Item.Conflict: not null }
            && (parsedMutation.SourceDialect != provider.Type
                || !((provider.Type == SqlAgentToolType.Sqlite
                      && provider.GetType() == typeof(HsSqlAgent.Provider.Sqlite.SqliteProvider))
                  || (provider.Type == SqlAgentToolType.Postgres
                      && provider.GetType() == typeof(HsSqlAgent.Provider.PostgreSql.PostgresProvider)))
                || _schemaSnapshotSource is not NativeDmlSchemaSnapshotService
                || _schemaFreshnessVerifier is not NativeDmlSchemaSnapshotService))
            throw new NotSupportedException(
                "Native SQLite/PostgreSQL conflict skip requires the built-in exact provider, physical schema capture and commit-time freshness verification.");
        if (parsedMutation.Syntax is S.Statement.InsertStatement { Item: { Input: S.InsertInput.QuerySource } }
            && (parsedMutation.SourceDialect != provider.Type
                || provider.Type is not (SqlAgentToolType.Sqlite or SqlAgentToolType.Postgres or SqlAgentToolType.MySQL)))
            throw new NotSupportedException(
                "INSERT SELECT source-row approval requires native SQLite, PostgreSQL or MySQL only.");
        if (parsedMutation.Syntax is S.Statement.InsertStatement { Item: { Input: S.InsertInput.QuerySource } sourceInsert })
        {
            // Source read permission is separate from target write permission.
            // Deny before even fetching physical source metadata.
            var sourceShape = NativeInsertSelectSafety.RequireShape(
                sourceInsert, parsedMutation.SourceDialect, provider.Type, policy.DmlMaxAffectedRows);
            if (allowedTables is not null
                && !allowedTables.Any(table => string.Equals(table, sourceShape.PhysicalSource,
                    provider.Type is SqlAgentToolType.Postgres or SqlAgentToolType.MySQL
                        ? StringComparison.Ordinal
                        : StringComparison.OrdinalIgnoreCase)))
                throw new UnauthorizedAccessException(
                    "INSERT SELECT source table is not in the authorized table scope.");
        }
        ValidateApprovalContextFields(approvalContext);
        if (provider.Type != approvalContext.Provider)
            throw new InvalidOperationException("DML approval provider does not match the current execution context.");
        var approvalContextFingerprint = ComputeApprovalContextFingerprint(approvalContext);
        if (_schemaSnapshotSource is not null && _schemaFreshnessVerifier is null)
            throw new InvalidOperationException(
                "Strict DML schema snapshot compilation requires a live schema freshness verifier; preview rejected.");

        var validationContext = new SqlPlanValidationContext(
            ComputePolicyVersion(policy, allowedTables),
            allowedTables);
        var compilationPolicy = new DmlCompilationPolicy(
            policy.RequireWhereForUpdate,
            policy.RequireWhereForDelete,
            policy.AllowFullTableUpdate,
            policy.AllowFullTableDelete);

        VerifiedRuntimeServerProfile verifiedProfile;
        ValidatedDmlPlan plan;
        await using (var verificationConnection = provider.Connections.Create(connectionString))
        {
            await verificationConnection.OpenAsync(cancellationToken);
            verifiedProfile = RuntimeServerProfileVerifier.Capture(provider.Type, verificationConnection);

            try
            {
                if (_schemaSnapshotSource is not null)
                {
                    var snapshot = await _schemaSnapshotSource.CaptureAsync(
                        verificationConnection, provider.Type, parsedMutation, cancellationToken)
                        ?? throw new InvalidOperationException(
                            "Live DML schema snapshot could not be captured; preview rejected.");
                    if (snapshot.Provider != parsedMutation.SourceDialect)
                        throw new InvalidOperationException(
                            "Captured DML schema snapshot dialect does not match the parsed SQL source; preview rejected.");
                    validationContext = validationContext.WithSchemaSnapshot(snapshot);
                }
                plan = await new DmlPlanFactory(provider.Metadata).CreateWithMetadataConnectionAsync(
                    verificationConnection,
                    connectionString,
                    parsedMutation,
                    provider.Type,
                    validationContext,
                    compilationPolicy,
                    DmlRowIdentityAssurance.Strict,
                    policy.DmlMaxAffectedRows,
                    cancellationToken: cancellationToken,
                    targetProfile: verifiedProfile.TargetProfile);
                _compileEvidenceObserver?.Observe(plan.MutationCommand.CompileEvidence);
            }
            catch (Exception exception)
            {
                _compileEvidenceObserver?.Observe(exception);
                throw;
            }
        }

        var coordinator = new DmlCoordinator(
            provider.Connections,
            _timeProvider,
            _challengeStore,
            previewTransactionFactory: ResolvePreviewTransactions(provider),
            schemaFreshnessVerifier: _schemaFreshnessVerifier);
        var preview = await coordinator.PreviewAsync(
            connectionString,
            plan,
            approvalContextFingerprint,
            cancellationToken,
            verifiedProfile.ServerVersionIdentity);

        return new TypedDmlApprovalSession(plan, preview, verifiedProfile.ServerVersionIdentity)
        {
            PreviewConnectionFingerprint = ComputePreviewConnectionFingerprint(provider.Type, connectionString)
        };
    }

    public async Task<TypedDmlTransactionApprovalSession> PreviewTransactionAsync(
        ISqlProvider provider,
        string connectionString,
        SqlMutationBatch parsedBatch,
        SecurityPolicyModel policy,
        IReadOnlySet<string>? allowedTables,
        DmlApprovalExecutionContext approvalContext,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parsedBatch);
        if (parsedBatch.Count == 0)
            throw new InvalidOperationException("DML transaction must contain at least one statement.");
        if (parsedBatch.Count > MaxStatementsPerTransaction)
            throw new UnauthorizedAccessException(
                $"DML transaction contains {parsedBatch.Count} statements; maximum is {MaxStatementsPerTransaction}.");

        // A bounded physical-source INSERT SELECT may be one member of an
        // already-approved SQLite atomic batch. Do not promote the single-
        // statement source proof to a different provider, multiple source
        // insertions, or a caller-supplied virtual schema/freshness attestation.
        if (parsedBatch.Statements.Any(item => item.Syntax is S.Statement.MergeStatement))
            throw new NotSupportedException(
                "SQL Server MERGE approval is single-statement only; atomic MERGE batches require independent cross-statement evidence.");
        if (parsedBatch.Statements.Any(item => item.Syntax is S.Statement.InsertStatement { Item.Conflict: not null }))
            throw new NotSupportedException(
                "Native conflict skip is single-statement only; atomic conflict batches require a separate cross-statement proof.");

        var sourceInsertCount = parsedBatch.Statements.Count(item =>
            item.Syntax is S.Statement.InsertStatement { Item: { Input: S.InsertInput.QuerySource } });
        if (sourceInsertCount > 0
            && (provider.Type != SqlAgentToolType.Sqlite
                || parsedBatch.Count < 2
                || sourceInsertCount != 1
                || parsedBatch.Statements.Any(item => item.SourceDialect != SqlAgentToolType.Sqlite)
                || _schemaSnapshotSource is not NativeDmlSchemaSnapshotService
                || _schemaFreshnessVerifier is not NativeDmlSchemaSnapshotService))
            throw new NotSupportedException(
                "Atomic INSERT SELECT requires exactly one real SQLite physical-source proof " +
                "in a multi-statement SQLite batch and the built-in native schema attestation/verifier.");

        var builder = ImmutableArray.CreateBuilder<TypedDmlApprovalSession>(parsedBatch.Count);
        try
        {
            foreach (var statement in parsedBatch.Statements)
            {
                EnsureSupportedStatement(statement.Syntax);
                builder.Add(await PreviewAsync(
                    provider,
                    connectionString,
                    statement,
                    policy,
                    allowedTables,
                    approvalContext,
                    cancellationToken));
            }
        }
        catch
        {
            await CleanupChildChallengesBestEffortAsync(builder);
            throw;
        }

        try
        {
            var statements = builder.ToImmutable();
            var totalLong = statements.Sum(x => (long)x.Preview.AffectedRows);
            if (totalLong > int.MaxValue)
            {
                throw new UnauthorizedAccessException("DML transaction affected row count exceeds the supported integer range.");
            }
            var total = (int)totalLong;
            if (policy.DmlMaxAffectedRows > 0 && total > policy.DmlMaxAffectedRows)
            {
                throw new UnauthorizedAccessException(
                    $"Security policy denied DML transaction: affectedRows={total} exceeds maximum {policy.DmlMaxAffectedRows}.");
            }

            var policyVersion = statements[0].Plan.PolicyVersion;
            if (statements.Any(x => !string.Equals(x.Plan.PolicyVersion, policyVersion, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("DML transaction statements were compiled under different security policy versions.");
            }

            var serverVersion = statements[0].VerifiedServerVersionIdentity;
            if (string.IsNullOrWhiteSpace(serverVersion)
                || statements.Any(x => !string.Equals(x.VerifiedServerVersionIdentity, serverVersion, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("DML transaction statements were previewed against different runtime server versions.");
            }

            var planFingerprint = ComputeTransactionPlanFingerprint(statements);
            var evidenceFingerprint = ComputeTransactionEvidenceFingerprint(statements);
            var approvalContextFingerprint = ComputeApprovalContextFingerprint(approvalContext);
            var now = _timeProvider.GetUtcNow();
            var expiresAt = statements.Min(x => x.Preview.Challenge.ExpiresAt);
            if (expiresAt <= now)
            {
                throw new InvalidOperationException("DML transaction approval expired during preview.");
            }

            var challenge = new DmlApprovalChallenge(
                planFingerprint,
                evidenceFingerprint,
                total,
                policyVersion,
                approvalContextFingerprint,
                now,
                expiresAt,
                Guid.NewGuid().ToString("N"));
            // Redis and in-memory stores atomically swap all child approvals for
            // this aggregate. A failed promotion must never expose a usable batch
            // or partially consume its child challenges.
            if (!await _challengeStore.TryPromoteAsync(
                    statements.Select(x => x.Preview.Challenge).ToArray(),
                    challenge,
                    cancellationToken))
                throw new InvalidOperationException(
                    "DML transaction approval promotion failed: a child was changed, consumed or expired, or the aggregate nonce was already registered.");
            return new TypedDmlTransactionApprovalSession(statements, challenge);
        }
        catch
        {
            // Cleanup must not inherit the caller's cancelled token. These
            // child approvals were never returned as a usable batch.
            await CleanupChildChallengesBestEffortAsync(builder);
            throw;
        }
    }

    public async Task<DmlCommitResult> CommitAsync(
        ISqlProvider provider,
        string connectionString,
        TypedDmlApprovalSession session,
        SecurityPolicyModel currentPolicy,
        IReadOnlySet<string>? currentAllowedTables,
        DmlApprovalExecutionContext currentApprovalContext,
        CancellationToken cancellationToken = default,
        DmlTargetCommitWitnessEvidence? witnessEvidence = null,
        bool requireExecutionFence = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(currentPolicy);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        // Strict mode must also be enforced at commit. An approval session
        // created before this host enabled native schema capture (or supplied
        // from another runtime) must never silently run as legacy DML.
        if (_schemaSnapshotSource is not null && session.Plan.SchemaSnapshot is null)
            throw new InvalidOperationException(
                "Strict DML schema freshness requires a schema-attested approval; request a new preview.");

        var currentPolicyVersion = ComputePolicyVersion(currentPolicy, currentAllowedTables);
        if (!string.Equals(currentPolicyVersion, session.Plan.PolicyVersion, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "DML security policy or table authorization changed after preview; request a new preview before committing.");

        ValidateApprovalContextFields(currentApprovalContext);
        var currentApprovalContextFingerprint = ComputeApprovalContextFingerprint(currentApprovalContext);
        if (!string.Equals(
                currentApprovalContextFingerprint,
                session.Preview.Challenge.ApprovalContextFingerprint,
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "DML approval execution context changed after preview; request a new preview before committing.");

        EnsureApprovedConnectionTarget(session.PreviewConnectionFingerprint, provider.Type, connectionString);

        if (currentApprovalContext.Provider != session.Plan.MutationCommand.TargetProvider
            || provider.Type != session.Plan.MutationCommand.TargetProvider)
            throw new InvalidOperationException("DML provider changed between preview and commit.");

        if (session.VerifiedServerVersionIdentity is null)
            throw new InvalidOperationException(
                "DML approval session is missing verified runtime server-version identity; request a new preview before committing.");

        var coordinator = new DmlCoordinator(
            provider.Connections,
            _timeProvider,
            _challengeStore,
            previewTransactionFactory: ResolvePreviewTransactions(provider),
            schemaFreshnessVerifier: _schemaFreshnessVerifier,
            targetCommitWitness: _targetCommitWitness,
            targetExecutionFence: _targetExecutionFence);
        return await coordinator.CommitAsync(
            connectionString,
            session.Plan,
            session.Preview.Challenge,
            currentApprovalContextFingerprint,
            cancellationToken,
            session.VerifiedServerVersionIdentity,
            witnessEvidence,
            requireExecutionFence);
    }

    public async Task<DmlCommitResult> CommitTransactionAsync(
        ISqlProvider provider,
        string connectionString,
        TypedDmlTransactionApprovalSession session,
        SecurityPolicyModel currentPolicy,
        IReadOnlySet<string>? currentAllowedTables,
        DmlApprovalExecutionContext currentApprovalContext,
        CancellationToken cancellationToken = default,
        DmlTargetCommitWitnessEvidence? witnessEvidence = null,
        bool requireExecutionFence = false)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(currentPolicy);
        if (session.Statements.IsDefaultOrEmpty)
            throw new InvalidOperationException("DML transaction approval session is empty.");

        // Mixed proof/legacy batches cannot downgrade the newly enabled
        // snapshot policy. Validate every statement before consuming the
        // aggregate approval or opening a database transaction.
        if (_schemaSnapshotSource is not null
            && session.Statements.Any(x => x.Plan.SchemaSnapshot is null))
            throw new InvalidOperationException(
                "Strict DML schema freshness requires every transaction statement to carry a schema-attested approval; request a new preview.");

        var currentPolicyVersion = ComputePolicyVersion(currentPolicy, currentAllowedTables);
        if (!string.Equals(currentPolicyVersion, session.Challenge.PolicyVersion, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "DML security policy or table authorization changed after transaction preview; request a new preview.");

        ValidateApprovalContextFields(currentApprovalContext);
        var contextFingerprint = ComputeApprovalContextFingerprint(currentApprovalContext);
        if (!string.Equals(contextFingerprint, session.Challenge.ApprovalContextFingerprint, StringComparison.Ordinal))
            throw new InvalidOperationException(
                "DML approval execution context changed after transaction preview; request a new preview.");

        var now = _timeProvider.GetUtcNow();
        if (session.Challenge.ExpiresAt <= now || session.Challenge.IssuedAt > now || string.IsNullOrWhiteSpace(session.Challenge.Nonce))
            throw new InvalidOperationException("DML transaction approval challenge is expired or invalid.");

        var expectedPlanFingerprint = ComputeTransactionPlanFingerprint(session.Statements);
        var expectedEvidenceFingerprint = ComputeTransactionEvidenceFingerprint(session.Statements);
        var total = checked(session.Statements.Sum(x => x.Preview.AffectedRows));
        if (!string.Equals(expectedPlanFingerprint, session.Challenge.PlanFingerprint, StringComparison.Ordinal)
            || !string.Equals(expectedEvidenceFingerprint, session.Challenge.RowSetFingerprint, StringComparison.Ordinal)
            || total != session.Challenge.AffectedRows)
            throw new InvalidOperationException("DML transaction plan, order, or preview evidence changed after approval.");

        var currentConnectionFingerprint = ComputePreviewConnectionFingerprint(provider.Type, connectionString);
        if (session.Statements.Any(statement =>
                string.IsNullOrWhiteSpace(statement.PreviewConnectionFingerprint)
                || !string.Equals(
                    statement.PreviewConnectionFingerprint, currentConnectionFingerprint,
                    StringComparison.Ordinal)))
            throw new InvalidOperationException(
                "DML approved connection target changed after preview; request a new preview before committing.");

        foreach (var statement in session.Statements)
        {
            if (provider.Type != statement.Plan.MutationCommand.TargetProvider
                || currentApprovalContext.Provider != statement.Plan.MutationCommand.TargetProvider)
                throw new InvalidOperationException("DML transaction provider changed between preview and commit.");
        }

        var serverVersion = session.Statements[0].VerifiedServerVersionIdentity;
        if (string.IsNullOrWhiteSpace(serverVersion)
            || session.Statements.Any(x => !string.Equals(x.VerifiedServerVersionIdentity, serverVersion, StringComparison.Ordinal)))
            throw new InvalidOperationException("DML transaction runtime server version changed within the approval session.");

        if (!await _challengeStore.TryConsumeAsync(session.Challenge, cancellationToken))
            throw new InvalidOperationException(
                "DML transaction approval challenge is unknown, modified, expired, or has already been consumed.");

        var coordinator = new DmlAtomicTransactionCoordinator(
            provider.Connections,
            schemaFreshnessVerifier: _schemaFreshnessVerifier,
            targetCommitWitness: _targetCommitWitness,
            targetExecutionFence: _targetExecutionFence);
        return await coordinator.CommitAsync(
            connectionString,
            session.Statements.Select(x => x.Plan).ToArray(),
            session.Statements.Select(x => x.Preview).ToArray(),
            cancellationToken,
            serverVersion,
            witnessEvidence,
            requireExecutionFence);
    }

    private async Task CleanupChildChallengesBestEffortAsync(
        IEnumerable<TypedDmlApprovalSession> statements)
    {
        // Cancellation and store timeouts must not mask the original preview
        // error. If Redis is unavailable, remaining child keys still expire
        // by TTL and no aggregate approval is ever exposed to the caller.
        foreach (var statement in statements)
        {
            try
            {
                await _challengeStore.TryConsumeAsync(
                    statement.Preview.Challenge, CancellationToken.None);
            }
            catch (Exception)
            {
                // Best effort only; the promotion itself remains atomic.
            }
        }
    }

    private static string ComputeTransactionPlanFingerprint(IReadOnlyList<TypedDmlApprovalSession> statements)
    {
        var material = new StringBuilder("dml-transaction-plan-v1").Append('|').Append(statements.Count);
        for (var i = 0; i < statements.Count; i++)
            material.Append('|').Append(i).Append(':').Append(statements[i].Plan.PlanFingerprint);
        return ComputeHash(material.ToString());
    }

    private static string ComputeTransactionEvidenceFingerprint(IReadOnlyList<TypedDmlApprovalSession> statements)
    {
        var material = new StringBuilder("dml-transaction-evidence-v1").Append('|').Append(statements.Count);
        for (var i = 0; i < statements.Count; i++)
        {
            var preview = statements[i].Preview;
            material.Append('|').Append(i)
                .Append(':').Append(preview.AffectedRows)
                .Append(':').Append(preview.Challenge.RowSetFingerprint ?? "-")
                .Append(':').Append(statements[i].Plan.PlanFingerprint)
                .Append(':').Append(preview.Challenge.ApprovalPlanBinding ?? "missing-plan-binding");
        }
        return ComputeHash(material.ToString());
    }

    private static string ComputeHash(string material) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));

    private IDmlPreviewTransactionFactory ResolvePreviewTransactions(ISqlProvider provider) =>
        _previewTransactionFactory
        ?? (provider as IProviderDmlPreviewTransactionSource)?.PreviewTransactions
        ?? DriverNeutralPreviewTransactions;

    internal static bool SupportsStatement(S.Statement statement) =>
        statement is S.Statement.MergeStatement { Item: var merge }
            ? SqlServerMergeMatchedDeleteSafety.IsBoundedShape(merge)
            : statement is S.Statement.UpdateStatement
            or S.Statement.DeleteStatement
            or S.Statement.InsertStatement { Item: { Input: S.InsertInput.Values, Conflict: null } }
        || statement is S.Statement.InsertStatement { Item: { Input: S.InsertInput.Values, Conflict: not null } conflictInsert }
            && NativeSingleRowConflictSafety.IsBoundedShape(conflictInsert)
        || statement is S.Statement.InsertStatement { Item: { Input: S.InsertInput.QuerySource, Conflict: null } insert }
            && (NativeInsertSelectSafety.IsBoundedShape(insert, SqlAgentToolType.Sqlite)
                || NativeInsertSelectSafety.IsBoundedShape(insert, SqlAgentToolType.Postgres)
                || NativeInsertSelectSafety.IsBoundedShape(insert, SqlAgentToolType.MySQL));

    internal static void EnsureSupportedStatement(S.Statement statement)
    {
        ArgumentNullException.ThrowIfNull(statement);
        if (SupportsStatement(statement)) return;

        if (statement is S.Statement.InsertStatement { Item.Conflict: not null })
            throw new NotSupportedException(
                "The typed DML approval runtime does not execute INSERT upsert/conflict clauses yet. A conflict can update or skip an existing row, so immutable INSERT payload approval is insufficient; existing-row impact must be previewed and revalidated first.");
        if (statement is S.Statement.InsertStatement)
            throw new NotSupportedException(
                "The typed DML runtime supports INSERT VALUES only. INSERT ... SELECT remains fail-closed until source-rowset approval semantics are defined.");
        throw new NotSupportedException(
            $"The typed DML runtime does not support statement '{statement.GetType().Name}'.");
    }

    private static string ComputePreviewConnectionFingerprint(
        SqlAgentToolType provider, string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        // Bind the provider and exact connection descriptor, not just Database/DataSource.
        // Host, port, credentials, catalog or file path changes require fresh approval.
        var material = "v1|" + FingerprintComponent(provider.ToString()) + "|" +
            FingerprintComponent(connectionString);
        return Convert.ToHexString(HMACSHA256.HashData(
            PreviewConnectionBindingKey, Encoding.UTF8.GetBytes(material)));
    }

    private static void EnsureApprovedConnectionTarget(
        string? expectedFingerprint, SqlAgentToolType provider, string connectionString)
    {
        if (string.IsNullOrWhiteSpace(expectedFingerprint)
            || !string.Equals(
                expectedFingerprint,
                ComputePreviewConnectionFingerprint(provider, connectionString),
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "DML approved connection target changed after preview; request a new preview before committing.");
    }

    internal static string ComputeApprovalContextFingerprint(DmlApprovalExecutionContext approvalContext)
    {
        ValidateApprovalContextFields(approvalContext);
        var material =
            "v1|" +
            FingerprintComponent(approvalContext.PrincipalIdentity) + "|" +
            FingerprintComponent(approvalContext.TargetIdentity) + "|" +
            FingerprintComponent(approvalContext.Provider.ToString()) + "|" +
            FingerprintComponent(approvalContext.DatabaseIdentity);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private static void ValidateApprovalContextFields(DmlApprovalExecutionContext approvalContext)
    {
        ArgumentNullException.ThrowIfNull(approvalContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalContext.PrincipalIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalContext.TargetIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalContext.DatabaseIdentity);
    }

    private static string FingerprintComponent(string value)
    {
        value ??= string.Empty;
        return Encoding.UTF8.GetByteCount(value) + ":" + value;
    }

    internal static string ComputePolicyVersion(SecurityPolicyModel policy, IReadOnlySet<string>? allowedTables)
    {
        ArgumentNullException.ThrowIfNull(policy);
        var tables = allowedTables is null
            ? string.Empty
            : string.Join(',', allowedTables.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
        var material =
            $"requireUpdateWhere={policy.RequireWhereForUpdate};" +
            $"requireDeleteWhere={policy.RequireWhereForDelete};" +
            $"allowFullUpdate={policy.AllowFullTableUpdate};" +
            $"allowFullDelete={policy.AllowFullTableDelete};" +
            $"maxAffected={policy.DmlMaxAffectedRows};" +
            $"updatedTicks={policy.UpdatedAt?.ToUniversalTime().Ticks ?? 0L};" +
            $"tables={tables}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }
}

public sealed record TypedDmlApprovalSession(
    ValidatedDmlPlan Plan,
    DmlPreview Preview,
    string? VerifiedServerVersionIdentity = null)
{
    // Server-local proof; neither an MCP-supplied field nor a durable payload contract.
    // Missing legacy proof is rejected before challenge consumption or DB access.
    internal string? PreviewConnectionFingerprint { get; init; }
}

public sealed record TypedDmlTransactionApprovalSession(
    ImmutableArray<TypedDmlApprovalSession> Statements,
    DmlApprovalChallenge Challenge);

public sealed record DmlApprovalExecutionContext(
    string PrincipalIdentity,
    string TargetIdentity,
    SqlAgentToolType Provider,
    string DatabaseIdentity);
