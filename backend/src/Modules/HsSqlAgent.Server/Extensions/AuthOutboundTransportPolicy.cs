namespace HsSqlAgent.Server.Extensions;

internal static class AuthOutboundTransportPolicy
{
    internal static void ValidateAuthority(string authority, bool requireHttps)
    {
        if (!Uri.TryCreate(authority, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || string.IsNullOrEmpty(uri.Host) ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0 ||
            (requireHttps && uri.Scheme != "https"))
            throw new InvalidOperationException("OIDC Authority must be a valid HTTP(S) issuer URL without credentials, query or fragment; HTTPS is required in strict mode.");
    }

    internal static bool IsHttpsEndpoint(Uri? uri) =>
        uri is { IsAbsoluteUri: true, Scheme: "https" } &&
        uri.Host.Length != 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    internal static void RequireHttpsEndpoint(string? endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !IsHttpsEndpoint(uri))
            throw new InvalidOperationException("OIDC identity-provider redirect requires a valid HTTPS endpoint.");
    }
}

internal sealed class OidcHttpsBackchannelHandler : DelegatingHandler
{
    internal OidcHttpsBackchannelHandler() : base(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!AuthOutboundTransportPolicy.IsHttpsEndpoint(request.RequestUri))
            throw new HttpRequestException("OIDC backchannel requires a valid HTTPS endpoint.");
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode is >= 300 and < 400)
        {
            response.Dispose();
            throw new HttpRequestException("OIDC backchannel redirects are not permitted.");
        }
        return response;
    }
}
