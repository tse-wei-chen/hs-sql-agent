using System.Security.Cryptography;
using System.Text;
using Common.Services;

namespace HsSqlAgent.Server.Services;

internal static class SigningSecretPolicy
{
    internal static string? FindConflict(SecretProtectionSettings settings, string? jwt, string? mcp)
    {
        var jwtBytes = jwt is null ? null : Encoding.UTF8.GetBytes(jwt);
        var mcpBytes = mcp is null ? null : Encoding.UTF8.GetBytes(mcp);
        try
        {
            if (jwtBytes is { Length: > 0 } && mcpBytes is not null &&
                jwtBytes.AsSpan().SequenceEqual(mcpBytes))
                return "JWT and MCP HMAC signing secrets must be independent.";

            foreach (var value in settings.DatabasePasswords.Keys.Values
                         .Concat(settings.DmlPayloads.Keys.Values).Append(settings.DmlFingerprintKey))
            {
                var key = CryptoService.DecodeKey(value);
                try
                {
                    if (Matches(key, jwt, jwtBytes) || Matches(key, mcp, mcpBytes))
                        return "A protection key is reused as an MCP HMAC or JWT signing secret.";
                }
                finally { CryptographicOperations.ZeroMemory(key); }
            }
            return null;
        }
        finally
        {
            if (jwtBytes is not null) CryptographicOperations.ZeroMemory(jwtBytes);
            if (mcpBytes is not null) CryptographicOperations.ZeroMemory(mcpBytes);
        }
    }

    private static bool Matches(byte[] key, string? configured, byte[]? bytes)
    {
        if (configured is null || bytes is null) return false;
        if (key.AsSpan().SequenceEqual(bytes)) return true;

        // Reject reuse in the protection ring's Base64 representation as well.
        Span<byte> decoded = stackalloc byte[32];
        try
        {
            return Convert.TryFromBase64String(configured, decoded, out var written) &&
                written == key.Length && key.AsSpan().SequenceEqual(decoded);
        }
        finally { CryptographicOperations.ZeroMemory(decoded); }
    }
}
