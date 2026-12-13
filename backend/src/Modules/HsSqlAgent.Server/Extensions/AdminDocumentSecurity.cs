using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;

namespace HsSqlAgent.Server.Extensions;

/// <summary>Document-only defense in depth for the trusted packaged SPA.</summary>
internal static class AdminDocumentSecurity
{
    private static readonly Regex Script = new(
        """<script\b[^>]*>(?<body>.*?)</script\s*>""",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    internal static string CreatePolicy(string html)
    {
        // HTML tokenization normalizes line endings. Hash the exact script
        // text of the served shell, including any public mount rewriting.
        var hashes = Script.Matches(html.Replace("\r\n", "\n").Replace('\r', '\n'))
            .Select(match => match.Groups["body"].Value)
            .Where(body => body.Length != 0)
            .Select(body => "'sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(body))) + "'")
            .Distinct(StringComparer.Ordinal);
        return "default-src 'none'; script-src 'self' " + string.Join(" ", hashes) +
            "; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; " +
            "connect-src 'self'; worker-src 'self' blob:; object-src 'none'; base-uri 'none'; " +
            "frame-ancestors 'none'; form-action 'self'";
    }

    internal static void Apply(HttpResponse response, string policy)
    {
        // Multiple CSP policies intersect; never replace a host's policy.
        response.Headers.Append("Content-Security-Policy", policy);
        response.Headers.TryAdd("Referrer-Policy", "no-referrer");
        response.Headers.TryAdd("X-Content-Type-Options", "nosniff");
        response.Headers.CacheControl = "no-store";
    }

    internal static void PrepareStaticDocument(StaticFileResponseContext context)
    {
        if (!string.Equals(Path.GetExtension(context.File.Name), ".html", StringComparison.OrdinalIgnoreCase))
            return;

        // Root default files and fallback HTML share the same policy.
        // The file provider is trusted; never hash request-supplied markup.
        using var reader = new StreamReader(context.File.CreateReadStream());
        Apply(context.Context.Response, CreatePolicy(reader.ReadToEnd()));
    }
}
