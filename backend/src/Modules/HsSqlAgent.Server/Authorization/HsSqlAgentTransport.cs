using HsSqlAgent.Server.Extensions;
using HsSqlAgent.Server.Models;
using Microsoft.AspNetCore.Http;

namespace HsSqlAgent.Server.Authorization;

internal static class HsSqlAgentTransport
{
    internal static bool IsAllowed(HttpRequest request)
    {
        // Use the server-resolved scheme, never parse arbitrary forwarded headers.
        if (request.IsHttps) return true;
        if (request.Scheme != "http" ||
            (!request.Host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
             request.Host.Host != "127.0.0.1"))
            return false;

        var services = request.HttpContext.RequestServices;
        return services.GetService(typeof(HsSqlAgentRegistrationState))
                   is HsSqlAgentRegistrationState { AllowLoopbackHttp: true } ||
               services.GetService(typeof(HsSqlAgentBuiltInAuthOptions))
                   is HsSqlAgentBuiltInAuthOptions { AllowLoopbackHttp: true };
    }
}
