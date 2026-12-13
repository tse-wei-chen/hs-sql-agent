namespace HsSqlAgent.Server.Services;

internal enum DdlApprovalVerdict
{
    Mismatch,
    Pending,
    Denied,
    Approved
}

/// <summary>Validate the response to the exact ephemeral DDL challenge.
/// Provider-specific expiry, policy and physical checks remain mandatory.</summary>
internal static class DdlApprovalDecisionPolicy
{
    internal static DdlApprovalVerdict Evaluate(
        DdlApprovalDecision? decision, string requestId, string fingerprint, string principalIdentity)
    {
        if (decision is null
            || !string.Equals(decision.RequestId, requestId, StringComparison.Ordinal)
            || !string.Equals(decision.ApprovalFingerprint, fingerprint, StringComparison.Ordinal))
            return DdlApprovalVerdict.Mismatch;
        if (decision.State == DdlApprovalState.Pending)
            return DdlApprovalVerdict.Pending;
        return decision.State == DdlApprovalState.Approved
            && !string.IsNullOrWhiteSpace(decision.ApproverIdentity)
            && !string.Equals(decision.ApproverIdentity, principalIdentity, StringComparison.Ordinal)
            ? DdlApprovalVerdict.Approved
            : DdlApprovalVerdict.Denied;
    }
}
