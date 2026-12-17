using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using HsSqlAgent.Provider.Abstractions;

namespace SqlAgent.Service.Core.Execution;

/// <summary>
/// Non-mutating deployment readiness probe on the *actual target connection*.
/// Proves that the selected worker identity can insert both target-fence and
/// witness evidence inside one transaction and that rollback removes both.
/// No application SQL is issued and the probe NEVER commits to the target.
///
/// This is not evidence that old workers have had their credentials revoked,
/// nor that independently connected databases share the same authority.
/// </summary>
public sealed class DmlTargetFenceReadinessProbe
{
    /// <summary>
    /// Verify only the built-in, audited relational implementations. It is
    /// unsafe to accept a caller-supplied no-op fence or witness as proof.
    /// </summary>
    public Task VerifyAsync(
        DbConnection openConnection,
        SqlAgentToolType provider,
        CancellationToken cancellationToken = default) =>
        VerifyWithDependenciesAsync(
            openConnection, provider,
            new RelationalDmlTargetExecutionFence(),
            new RelationalDmlTargetCommitWitness(), cancellationToken);

    // Test seam for forced witness errors. It is not part of the public
    // operator readiness contract and cannot be used by external consumers
    // to substitute a no-op proof.
    internal async Task VerifyWithDependenciesAsync(
        DbConnection openConnection,
        SqlAgentToolType provider,
        IDmlTargetExecutionFence fence,
        IDmlTargetCommitWitness witness,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(openConnection);
        ArgumentNullException.ThrowIfNull(fence);
        ArgumentNullException.ThrowIfNull(witness);
        if (openConnection.State != ConnectionState.Open)
            throw new InvalidOperationException(
                "Target fence readiness requires an open connection using the intended v3 DML identity.");

        var evidence = new DmlTargetCommitWitnessEvidence(
            "fence-probe-" + Guid.NewGuid().ToString("N"),
            Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        // Keep the request ID, but guarantee a different fingerprint so that
        // UNIQUE(EVIDENCE_FINGERPRINT) cannot masquerade as request uniqueness.
        var conflictingEvidence = evidence with
        {
            EvidenceFingerprint = new string(evidence.EvidenceFingerprint[0] == '0' ? '1' : '0', 64)
        };

        // Phase 1: both real writes must enlist in one physical DML
        // transaction, and (except for Oracle) the fence REQUEST_ID must be UNIQUE. A table
        // that merely accepts INSERT/ROLLBACK is NOT a valid fence.
        await using (var transaction = await openConnection.BeginTransactionAsync(
                         IsolationLevel.Serializable, cancellationToken))
        {
            try
            {
                await fence.AdmitAsync(
                    openConnection, transaction, provider, evidence, cancellationToken);
                await witness.WriteAsync(
                    openConnection, transaction, provider, evidence, cancellationToken);

                // Oracle's intentional duplicate INSERT can raise a serialization
                // conflict instead of ORA-00001. Prove that constraint in phase 2.
                if (provider != SqlAgentToolType.Oracle)
                    await VerifyFenceUniquenessAsync(transaction);
            }
            catch (Exception failure)
            {
                await DmlTransactionFailureRecovery.RollbackWithoutMaskingAsync(
                    transaction, failure);
                DmlTransactionFailureRecovery.ThrowIfRollbackUnconfirmed(failure);
                throw;
            }

            // A duplicate-key error may abort the entire transaction (e.g.
            // PostgreSQL). Always roll back before starting the second probe.
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await transaction.RollbackAsync(cleanup.Token);
        }

        // Phase 2: the witness REQUEST_ID must also be UNIQUE. Include the
        // matching admission to support deployments with a witness→fence
        // foreign key. Again, no probe transaction is ever committed.
        //
        // Oracle can report ORA-08177 on either intentional duplicate INSERT
        // at SERIALIZABLE. It is NOT proof of a physical unique constraint.
        // Phase 1 still proves both real writes and rollback at SERIALIZABLE.
        // Diagnose both Oracle keys at READ COMMITTED, requiring ORA-00001
        // for each. Oracle rolls back the failed statement, not the transaction.
        // All other providers keep both diagnostics at SERIALIZABLE.
        var witnessUniquenessIsolation = provider == SqlAgentToolType.Oracle
            ? IsolationLevel.ReadCommitted
            : IsolationLevel.Serializable;
        await using (var transaction = await openConnection.BeginTransactionAsync(
                         witnessUniquenessIsolation, cancellationToken))
        {
            try
            {
                await fence.AdmitAsync(
                    openConnection, transaction, provider, evidence, cancellationToken);
                await witness.WriteAsync(
                    openConnection, transaction, provider, evidence, cancellationToken);

                if (provider == SqlAgentToolType.Oracle)
                    await VerifyFenceUniquenessAsync(transaction);

                // Different evidence fingerprint prevents an unrelated
                // UNIQUE(EVIDENCE_FINGERPRINT) from spoofing request uniqueness.
                var duplicateRejected = false;
                try
                {
                    await witness.WriteAsync(
                        openConnection, transaction, provider,
                        conflictingEvidence,
                        cancellationToken);
                }
                catch (DbException ex) when (ProviderUniqueKeyErrors.IsUniqueViolation(provider, ex))
                {
                    duplicateRejected = true;
                }

                if (!duplicateRejected)
                    throw new InvalidOperationException(
                        "Target fence readiness failed: witness REQUEST_ID is not physically unique. " +
                        "A database-enforced unique key on REQUEST_ID is required.");
            }
            catch (Exception failure)
            {
                await DmlTransactionFailureRecovery.RollbackWithoutMaskingAsync(
                    transaction, failure);
                DmlTransactionFailureRecovery.ThrowIfRollbackUnconfirmed(failure);
                throw;
            }

            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await transaction.RollbackAsync(cleanup.Token);
        }

        // The second, committed-visibility check catches a provider that
        // writes outside the enrolled transaction or uses nontransactional
        // storage. A missing/unreadable table must fail closed.
        var admission = await fence.ReadAsync(
            openConnection, provider, evidence.RequestId, cancellationToken);
        var observedWitness = await witness.ReadFingerprintAsync(
            openConnection, provider, evidence.RequestId, cancellationToken);
        if (admission is not null || observedWitness is not null)
            throw new InvalidOperationException(
                "Target fence readiness failed: rolled-back admission or witness remains visible. " +
                "Do not enable fenced DML on this target or connection identity.");

        async Task VerifyFenceUniquenessAsync(DbTransaction transaction)
        {
            // Opposing kinds and different fingerprints must still collide
            // on the same request ID. Neither unrelated key proves fencing.
            try
            {
                await ((RelationalDmlTargetExecutionFence)fence).VerifyOpposingKindUniqueAsync(
                    openConnection, transaction, provider, conflictingEvidence, cancellationToken);
            }
            catch (DbException ex) when (ProviderUniqueKeyErrors.IsUniqueViolation(provider, ex))
            {
                return;
            }

            throw new InvalidOperationException(
                "Target fence readiness failed: REQUEST_ID allowed both Admitted and Revoked. " +
                "A database-enforced unique key on REQUEST_ID alone is required.");
        }
    }
}
