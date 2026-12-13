using Admin.Service.Data.Entites;

namespace Admin.Service.Models;

public static class DbManagementPasswordPolicy
{
    public static bool RequiresPassword(string? sqlProvider)
        => !string.Equals(sqlProvider, "Sqlite", StringComparison.OrdinalIgnoreCase);

    // Null and empty are equivalent for optional connection fields. Otherwise
    // compare exactly, including transport options; do not reinterpret a
    // provider's destination or TLS defaults when deciding to reuse a secret.
    public static bool ConnectionIdentityChanged(DbManagement current, string? provider,
        string? host, string? port, string? username, string? database, string? extraSettings)
        => (current.SqlProvider ?? "") != (provider ?? "") ||
           (current.Host ?? "") != (host ?? "") ||
           (current.Port ?? "") != (port ?? "") ||
           (current.Username ?? "") != (username ?? "") ||
           (current.Database ?? "") != (database ?? "") ||
           (current.ExtraSettings ?? "") != (extraSettings ?? "");
}
