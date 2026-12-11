using System.Text.Json;
namespace Common.Services;

public static class ConnectionExtraSettings
{
    public static void Validate(string? value) => Validate(value, null);

    public static void Validate(string? value, string? provider)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        try
        {
            using var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new ArgumentException("ExtraSettings must be an object.");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var supported = property.Name switch
                {
                    "Encrypt" or "TrustServerCertificate" => property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    "SslMode" => (string.Equals(provider, "Postgres", StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(provider, "MySQL", StringComparison.OrdinalIgnoreCase)) &&
                                 property.Value.ValueKind == JsonValueKind.String &&
                                 property.Value.GetString() is "VerifyFull" or "DriverDefault",
                    "OracleTls" => string.Equals(provider, "Oracle", StringComparison.OrdinalIgnoreCase) &&
                                   property.Value.ValueKind == JsonValueKind.String &&
                                   property.Value.GetString() is "Tcps" or "DriverDefault",
                    "WireCrypt" => string.Equals(provider, "Firebird", StringComparison.OrdinalIgnoreCase) &&
                                   property.Value.ValueKind == JsonValueKind.String &&
                                   property.Value.GetString() is "Required" or "DriverDefault",
                    _ => false
                };
                if (!seen.Add(property.Name) || !supported)
                    throw new ArgumentException("ExtraSettings contains an unsupported or duplicate transport option.");
            }
        }
        catch (JsonException) { throw new ArgumentException("ExtraSettings must be valid JSON containing only supported non-secret options."); }
    }
}
