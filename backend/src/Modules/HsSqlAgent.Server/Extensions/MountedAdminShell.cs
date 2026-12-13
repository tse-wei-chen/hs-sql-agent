using System.Text.RegularExpressions;

namespace HsSqlAgent.Server.Extensions;

/// <summary>Relocate the generated SPA entry shell, not compiled JS bundles.
/// Fail startup on an unknown build contract rather than serve a broken root shell.</summary>
internal static class MountedAdminShell
{
    private static readonly Regex BaseMarker = new(
        """<meta\s+name=["']hs-sql-agent-base["']\s+content=["']/["']\s*/?>""",
        RegexOptions.CultureInvariant);
    private static readonly Regex RuntimeBase = new(
        """(?<![\w])(?:"baseURL"|'baseURL'|baseURL)\s*:\s*["']/["']""",
        RegexOptions.CultureInvariant);
    private static readonly Regex AssetReference = new(
        """(?<attr>\b(?:href|src)=["'])/(?=(?:_nuxt/|favicon\.svg(?:["'])|hs-background\.webp(?:["'])))""",
        RegexOptions.CultureInvariant);

    internal static string Relocate(string html, string prefix, bool hostUi = false)
    {
        if (!Regex.IsMatch(prefix, @"\A(?:/[a-zA-Z0-9][a-zA-Z0-9_-]*)+\z"))
            throw new ArgumentException("Expected literal mount prefix.", nameof(prefix));
        if (BaseMarker.Matches(html).Count != 1 || RuntimeBase.Matches(html).Count != 1 ||
            !AssetReference.IsMatch(html))
            throw new InvalidOperationException("The packaged Admin UI does not contain the expected relocatable Nuxt shell contract. Rebuild the frontend with the matching Server version.");

        var baseUrl = prefix + "/";
        var marker = $"""<meta name="hs-sql-agent-base" content="{baseUrl}">""";
        if (hostUi) marker += """<meta name="hs-sql-agent-auth" content="host">""";
        html = BaseMarker.Replace(html, marker);
        html = RuntimeBase.Replace(html, match =>
            match.Value[..^2] + baseUrl + match.Value[^1]);
        return AssetReference.Replace(html, match => match.Groups["attr"].Value + baseUrl);
    }
}
