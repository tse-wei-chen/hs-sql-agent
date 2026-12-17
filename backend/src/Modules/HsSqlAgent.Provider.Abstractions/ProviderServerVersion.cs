using System.Data;
using System.Data.Common;

namespace HsSqlAgent.Provider.Abstractions;

/// <summary>
/// Reads driver-reported server version facts from a caller-owned open connection.
/// These facts are not a compiler capability proof or an execution authorization.
/// </summary>
public static class ProviderServerVersion
{
    public static string ReadIdentity(DbConnection openConnection)
    {
        ArgumentNullException.ThrowIfNull(openConnection);
        if (openConnection.State != ConnectionState.Open)
            throw new InvalidOperationException(
                "Verified runtime capability profile requires an open database connection.");

        return openConnection.ServerVersion?.Trim() ?? string.Empty;
    }

    /// <summary>
    /// Parses the reported version for compiler input; an unrecognized version remains unknown.
    /// The original identity must still be retained for execution-time comparison.
    /// </summary>
    public static Version? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (Version.TryParse(trimmed, out var exact)) return exact;

        for (var start = 0; start < trimmed.Length; start++)
        {
            if (!char.IsDigit(trimmed[start])) continue;

            var end = start;
            while (end < trimmed.Length
                   && (char.IsDigit(trimmed[end]) || trimmed[end] == '.'))
            {
                end++;
            }

            var candidate = trimmed[start..end].TrimEnd('.');
            if (Version.TryParse(candidate, out var embedded))
                return embedded;

            start = end;
        }

        return null;
    }
}
