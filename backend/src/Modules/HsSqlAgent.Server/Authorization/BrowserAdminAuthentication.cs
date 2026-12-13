using System.Security.Cryptography;
using System.Text;
using HsSqlAgent.Server.Extensions;
using Microsoft.AspNetCore.Http;

namespace HsSqlAgent.Server.Authorization;

// Only the built-in HsSqlAgent controller surface selects this credential.
// A browser cookie is never an implicit fallback for an explicit machine credential.
internal static class BrowserAdminAuthentication
{
    internal const string MountClaim = "hsa_browser_mount";
    internal const string RememberProperty = "hsa_remember";
    internal static string MfaCookieName(string prefix) =>
        "hs-sql-agent.mfa." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix))).ToLowerInvariant();

    internal static string CookieName(string prefix) =>
        "hs-sql-agent.browser." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(prefix))).ToLowerInvariant();

    internal static string PublicPrefix(HttpContext context)
    {
        var registration = context.RequestServices?.GetService(typeof(HsSqlAgentRegistrationState)) as HsSqlAgentRegistrationState;
        return registration is null ? string.Empty : registration.ExternalPathBase + registration.MountPrefix;
    }

    internal static string SelectAccessScheme(HttpContext context) =>
        context.Request.Cookies.ContainsKey(CookieName(PublicPrefix(context)))
            ? HsSqlAgentAuthenticationSchemes.BrowserSession
            : HsSqlAgentAuthenticationSchemes.Bearer;

    internal static bool IsBrowserRequest(HttpRequest request, bool requireOrigin) =>
        HsSqlAgentTransport.IsAllowed(request) &&
        HostAdminUi.IsBrowserRequest(request, requireOrigin) &&
        !request.Headers.ContainsKey("Authorization") &&
        !request.Headers.ContainsKey("X-API-Key") &&
        !request.Headers.ContainsKey("X-MCP-Server-Key");

    internal static bool IsAllowed(HttpRequest request) =>
        IsBrowserRequest(request, requireOrigin: !HttpMethods.IsGet(request.Method) &&
            !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method));
}
