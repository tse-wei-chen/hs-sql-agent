using System.Data;
using System.Data.Common;
using HsSqlAgent.Provider.Abstractions;

namespace SqlAgent.Service.Core.Execution;

public sealed record VerifiedRuntimeServerProfile(
    SqlProviderCapabilityProfile TargetProfile,
    string ServerVersionIdentity);

public static class RuntimeServerProfileVerifier
{
    public static VerifiedRuntimeServerProfile Capture(
        SqlAgentToolType provider,
        DbConnection openConnection)
    {
        var identity = ProviderServerVersion.ReadIdentity(openConnection);
        var serverVersion = ProviderServerVersion.Parse(identity);
        var targetProfile = serverVersion is null
            ? new SqlProviderCapabilityProfile(provider)
            : new SqlProviderCapabilityProfile(provider, ServerVersion: serverVersion);
        return new VerifiedRuntimeServerProfile(targetProfile, identity);
    }

    public static void EnsureMatches(
        DbConnection openConnection,
        string expectedServerVersionIdentity)
    {
        ArgumentNullException.ThrowIfNull(openConnection);
        if (openConnection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException(
                "Runtime server-version verification requires an open database connection.");
        }

        ArgumentNullException.ThrowIfNull(expectedServerVersionIdentity);
        var actual = ProviderServerVersion.ReadIdentity(openConnection);
        if (!string.Equals(actual, expectedServerVersionIdentity, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Database server version changed after compilation/approval " +
                $"(expected='{expectedServerVersionIdentity}', actual='{actual}'). Request a new plan or preview.");
        }
    }
}
