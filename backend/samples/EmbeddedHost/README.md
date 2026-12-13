# Embedded ASP.NET Core sample (develop)

Run the real packaged Admin UI, Admin API and MCP in an existing ASP.NET Core application without taking over the application's root routes. This sample tracks **unreleased develop APIs**, not the published 3.1.0 package. It uses .NET 10, built-in HsSqlAgent identity, SQLite for the Admin Store, and MCP Elicitation. It does not expose a development-only host authentication bypass.

## Local run

From this directory, with .NET 10 SDK, Node/pnpm (for the source build), and OpenSSL installed:

```bash
cp appsettings.Sample.json appsettings.json
# Run these only on first setup; retain the same five secrets across restarts.
dotnet user-secrets set 'SecretProtection:DatabasePasswords:Keys:db-1' "$(openssl rand -base64 32)"
dotnet user-secrets set 'SecretProtection:DmlPayloads:Keys:dml-1' "$(openssl rand -base64 32)"
dotnet user-secrets set 'SecretProtection:DmlFingerprintKey' "$(openssl rand -base64 32)"
dotnet user-secrets set 'McpKeySettings:HmacSecretKey' "$(openssl rand -hex 32)"
dotnet user-secrets set 'JwtSettings:SecretKey' "$(openssl rand -hex 32)"
ASPNETCORE_ENVIRONMENT=Development dotnet run -- --urls http://127.0.0.1:5080
```

Use only on loopback with disposable data. The sample configuration contains empty secret values deliberately; startup must fail without protected configuration. User secrets are for local development, not production storage. Do not re-run secret creation on an existing Admin Store. Back up keys securely. The sample references repository source by default; to test an explicitly built compatible package, pass `-p:HsSqlAgentPackageVersion=<version>` with a NuGet source containing that build. The currently published 3.1.0 package does not yet implement this develop contract.

| Surface | URL |
| --- | --- |
| Host health | http://127.0.0.1:5080/gateway/host/health |
| Admin UI | http://127.0.0.1:5080/gateway/sql-agent/ |
| Admin API | http://127.0.0.1:5080/gateway/sql-agent/api |
| MCP | http://127.0.0.1:5080/gateway/sql-agent/mcp |

Create the first local administrator in the UI before connecting a database. Register a least-privileged database identity, test its connection, and issue a database-bound MCP key. Keep the four default read/query tools; enable mutations only deliberately. The host health endpoint remains independent. The mounted API and MCP are not published at their root aliases.

## Integrate with your existing authentication

The sample chooses built-in identity. In a real application that already authenticates its users, keep its existing scheme, sign-in flow and authorization. Replace the registration with:

```csharp
using HsSqlAgent.Server.Authorization;

// Your existing authentication registration must establish HttpContext.User.
// This illustrative claim mapping grants only database-list access.
builder.Services.AddAuthorization(options => options.AddPolicy("SqlAgentAdmin", policy =>
    policy.RequireAuthenticatedUser().RequireAssertion(context =>
        context.Resource is HsSqlAgentPermissionResource resource &&
        resource.Permissions.Any(permission =>
            permission == "/runtime/db-management.view" &&
            context.User.HasClaim("permission", permission)))));

builder.AddHsSqlAgentEmbeddedHost("/sql-agent",
    hostAuthorizationPolicy: "SqlAgentAdmin", externalPathBase: "/gateway");
```

This policy is an example mapping to claims issued by a trusted host identity system, not a login implementation. Replace it with your real authorization policy and explicit canonical grants. Do not accept permissions supplied by browser requests. The host must authenticate the browser before the console can be used; an anonymous or unauthorized browser receives the 403 experience. Host identity mode does not register built-in identity endpoints or require the JWT secret; the MCP signing secret remains mandatory. Do not register built-in identity alongside host authorization. The application must keep web-compatible MVC JSON settings.

## Production deployment

- Use HTTPS, an externally reachable exact `Mcp:PublicEndpoint`, persistent Admin Store and protected stable secrets. Do not expose initial administrator registration to untrusted networks.
- Restore the configured external PathBase before routing/authentication. The sample expects the incoming request to retain `/gateway`; if a trusted reverse proxy strips it, restore it in host-owned middleware. Configure trusted forwarded headers before redirects/authentication; never trust arbitrary forwarded headers. Omit externalPathBase and UsePathBase together if no gateway prefix is used.
- Built-in OIDC redirect URI: `https://example.com/gateway/sql-agent/api/auth/oidc/signin`. The frontend login-code callback defaults to the public mount plus `/sso-callback`. Configure an exact trusted public origin, HTTPS metadata, role mapping and persistent Data Protection keys. Password-reset base URL must point to the mounted `/reset-password` page when SMTP is enabled.
- For Webhook approval, configure `DmlApproval:Provider=Webhook`, `DmlApproval:Webhook:Endpoint`, `DmlApproval:Webhook:CallbackUrl=https://example.com/gateway/sql-agent/webhooks/approvals`, and a separate stable signing secret. The signed callback is a machine endpoint, not a browser API. MCP Elicitation is the default.
- Host owns routing, authentication middleware, exception handling and telemetry; MCP key authentication is independent of either browser identity mode. Use the modular Server package for custom approval providers.

See the [Hosting package README](../../src/Modules/HsSqlAgent.Hosting/README.md) and [Server README](../../src/Modules/HsSqlAgent.Server/README.md). Package smoke CI compiles this sample against the actual built Hosting NuGet package; the existing packed consumer runs real HTTP and Chromium checks of both identity modes.
