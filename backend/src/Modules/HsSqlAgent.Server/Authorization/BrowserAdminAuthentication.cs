using System.Security.Cryptography;
using System.Text;
using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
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

    // Secure cookies remain mandatory even in the explicitly enabled local
    // profile. Host validation is not a substitute for a loopback-only listener.
    private static bool IsAllowedTransport(HttpRequest request) =>
        request.IsHttps ||
        (request.Scheme == "http" &&
         (request.Host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
          request.Host.Host == "127.0.0.1") &&
         request.HttpContext.RequestServices.GetService(typeof(HsSqlAgentBuiltInAuthOptions))
             is HsSqlAgentBuiltInAuthOptions { AllowLoopbackHttp: true });

    internal static bool IsBrowserRequest(HttpRequest request, bool requireOrigin) =>
        IsAllowedTransport(request) &&
        HostAdminUi.IsBrowserRequest(request, requireOrigin) &&
        !request.Headers.ContainsKey("Authorization") &&
        !request.Headers.ContainsKey("X-API-Key") &&
        !request.Headers.ContainsKey("X-MCP-Server-Key");

    internal static bool IsAllowed(HttpRequest request) =>
        IsBrowserRequest(request, requireOrigin: !HttpMethods.IsGet(request.Method) &&
            !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method));
}
