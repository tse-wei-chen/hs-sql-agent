# HsSqlAgent.Hosting


Secret protection now requires independent Base64-encoded random 32-byte keys for database passwords, DML payloads, and DML connection fingerprints. The standard host binds the `SecretProtection` configuration section; custom runtime registrations must set `options.SecretProtection`. Legacy encrypted passwords must be re-entered and approvals drained before upgrade. See the [documentation website](https://sql-agent.net/en/docs/).

Official batteries-included ASP.NET Core composition for HsSqlAgent.

Use this package when you want the same capability composition and configuration contract as the first-party `ToolBox` / Docker image. Use `HsSqlAgent.Server` directly when you need to replace individual capabilities, authentication, approval providers, UI, or middleware ordering.

## Install

```bash
dotnet add package HsSqlAgent.Hosting
```

`HsSqlAgent.Hosting` brings in the standard `HsSqlAgent.Server` runtime plus the official generic `HsSqlAgent.Approvals.Webhook` adapter. It does not add runtime NuGet/DLL plugin loading.

## Use

```csharp
using HsSqlAgent.Hosting;

var builder = WebApplication.CreateBuilder(args);

builder.AddHsSqlAgentStandardHost();

var app = builder.Build();

app.UseHsSqlAgentStandardHost();

await app.RunAsync();
```

The standard host owns HsSqlAgent's built-in runtime, Admin Store, built-in identity, MCP endpoint, Admin API/UI, telemetry, exception handling, and DML approval provider selection. URL binding and logging remain normal host-owned ASP.NET Core concerns.

### Configuration binding (develop)

Standard and embedded hosting consume the host's existing ASP.NET Core configuration, without adding providers or replacing their order. ToolBox uses the default configuration pipeline: base JSON, environment-specific JSON, development user secrets, optional mounted secret files, environment variables, then command-line arguments (highest precedence). Configure ordinary settings in JSON and inject secrets through the host's protected providers. Existing environment variables remain accepted.

Selected HsSqlAgent-owned sections use typed binding and reject unknown properties or invalid types rather than silently using defaults. Diagnostics identify the owning section (or exact legacy scalar key) without exposing conversion exception values. An embedded host's unselected identity and telemetry options are not validated. Restart after changing runtime configuration; this is not a live configuration reload contract.

`RateLimiter:PermitLimit` and `RateLimiter:WindowSeconds` are the canonical names; the existing `RateLimiting` keys remain fallback aliases. Existing Redis connection fallback order is unchanged. Explicit `DmlApprovalStore` settings are now bound to the existing runtime store options; the default remains Memory. This does not automatically enable distributed approvals or change Redis consistency guarantees.

The standalone URL setting uses the standard `urls` key first, with the existing `ASPNETCORE_URLS` configuration key retained as a fallback. No public NuGet options types or Bootstrap identifiers change in this step.

For editor assistance, use the [configuration JSON Schema](https://github.com/tse-wei-chen/hs-sql-agent/blob/develop/deploy/appsettings.schema.json). The standalone ToolBox also exposes `config validate` and `config doctor`, documented in the [deployment guide](https://github.com/tse-wei-chen/hs-sql-agent/blob/develop/deploy/README.md). These commands share standard Hosting registration but do not start the host or migrate the store. Embedded applications still own their provider pipeline and host startup checks.

### Named bootstrap resources (develop)

Prefer named objects for new deployments. The object name is the existing persisted `BootstrapId`; do not repeat it or rename it when migrating a live resource.

```json
{
  "Bootstrap": {
    "Enabled": true,
    "Databases": {
      "sales": {
        "Name": "Sales",
        "Provider": "Postgres",
        "Host": "postgres",
        "Port": "5432",
        "Database": "sales",
        "Username": "readonly",
        "McpKeys": {
          "sales-reader": {
            "Name": "Analytics",
            "AllowedTools": ["get_schemas", "get_tables", "get_columns", "execute_query_sql"]
          }
        }
      },
      "inventory": {
        "Provider": "Sqlite",
        "Database": "/app/data/inventory.db"
      }
    }
  }
}
```

Supply credentials through protected configuration, using stable paths rather than positional indices:

```dotenv
Bootstrap__Databases__sales__Password=
Bootstrap__Databases__sales__McpKeys__sales-reader__Key=
```

The empty values above are placeholders, not usable credentials. New keys require an explicit secret; existing keys retain the stored hash when no new secret is provided. Omitted or empty tool selection preserves existing grants on an existing key and defaults to the four read-only tools on a new key. DML is opt-in. Specify the four read-only tools explicitly to restrict a historical wildcard key. Named tool selections are arrays of individual tool names; the legacy indexed format continues to accept CSV.

Resource names start with a lowercase ASCII letter, then lowercase letters/digits separated optionally by single hyphens or underscores, up to 100 characters. MCP key names must be globally unique across all bootstrap databases (not just within each database). Keep existing identifiers exactly, including case; existing identifiers outside this naming convention must stay on the legacy indexed format until an explicit identity migration is supported. Do not move a key between databases as part of format migration. Mixed named/indexed resources and stale indexed overrides fail instead of being silently merged. An optional explicit `BootstrapId` must equal the resource name. The public modular Server List options remain unchanged.

Convert all database and key paths together, remove old indexed environment overrides, keep the same Admin Store and protection/HMAC keys, and restart. Removing an entry does not delete existing resources. The new named shape is a configuration adapter, not a reconciliation or deletion engine.

### Named connections and secret files (develop)

Declare each infrastructure connection once using its driver's normal connection string syntax. Non-secret connection options stay in JSON. Supply a separate password through protected configuration when required:

```json
{
  "Connections": {
    "admin": {
      "Provider": "Postgres",
      "ConnectionString": "Host=postgres;Port=5432;Database=hsqlagent;Username=agent;SSL Mode=Require"
    },
    "redis-main": {
      "Provider": "Redis",
      "ConnectionString": "redis:6379"
    }
  },
  "AdminDatabase": { "Connection": "admin" },
  "CacheConfig": { "Connection": "redis-main" },
  "RateLimiter": { "Connection": "redis-main", "FailureMode": "FailClosed" },
  "SecurityPolicySync": { "Connection": "redis-main" },
  "OutboundDeliverySync": { "Connection": "redis-main" },
  "SqlConcurrency": { "Connection": "redis-main", "FailureMode": "FailClosed" },
  "DmlApprovalStore": { "Connection": "redis-main" }
}
```

This example explicitly selects all six Redis-backed capabilities; selecting a single connection does not implicitly enable other capabilities. For a single-node SQLite Admin Store, use Provider `Sqlite` with a normal SQLite connection string. Each consumer retains its independent prefix, lease, failure mode and other policy options. The existing distributed SQL-concurrency topology and FailClosed restrictions still apply. Shared configuration is not a shared connection pool or an HA guarantee.

```dotenv
Connections__admin__Password=
Connections__redis-main__Password=
```

Use one password source: do not also put a password inside the named connection string. Alternatively inject the complete connection string as a secret. PostgreSQL and Redis use their native driver parsers; separate SQLite passwords are not supported. A Redis password that cannot round-trip through the driver's connection-string syntax is rejected, rather than interpreted as other options. References use the same lowercase name convention as named Bootstrap resources; AdminDatabase accepts Sqlite/Postgres and distributed consumers accept Redis. Missing or incompatible references and combinations with legacy Provider/ConnectionString fail. Remove old overrides when migrating. Legacy inline connection strings and their existing fallback order remain supported; a named connection is not implicitly inherited by a legacy consumer.

For the standalone Docker image, mount secret files under `/run/secrets` using the same double-underscore names (for example `Connections__admin__Password`, `JwtSettings__SecretKey`, or `SecretProtection__DatabasePasswords__Keys__db-1`). The native .NET Key-per-file provider loads those files between JSON/user secrets and environment variables. Environment and CLI overrides retain their normal precedence. Keep the files private, mount read-only and restart after a change. Do not put ordinary settings or unrelated files in that directory. No custom substitution syntax or secret manager is required. Embedded NuGet consumers retain ownership of their provider pipeline; they can register the standard `AddKeyPerFile` provider themselves before calling the Hosting preset, with their chosen precedence.

### Required secret protection configuration

Before calling `AddHsSqlAgentStandardHost()`, configure three **independent** randomly generated 32-byte Base64 secrets through the `SecretProtection` configuration section. Missing or invalid keys fail startup. Generate each key separately with `openssl rand -base64 32`, keep them stable across restarts, and use the same configuration on every node:

```json
{
  "SecretProtection": {
    "DatabasePasswords": { "ActiveKeyId": "db-1", "Keys": { "db-1": "<base64-32-byte-key-1>" } },
    "DmlPayloads": { "ActiveKeyId": "dml-1", "Keys": { "dml-1": "<base64-32-byte-key-2>" } },
    "DmlFingerprintKey": "<base64-32-byte-key-3>"
  }
}
```

The bracketed values are **invalid placeholders**, not usable key material. Supply production keys through protected configuration, environment variables or mounted secrets, never source control. The new runtime cannot decrypt legacy stored credentials; consult the [documentation website](https://sql-agent.net/en/docs/) before deploying.

## DML approval provider

The same configuration works in a .NET host and in the official Docker image.

MCP Elicitation is the default:

```json
{
  "DmlApproval": {
    "Provider": "McpElicitation"
  }
}
```

To use the official generic Webhook adapter:

```json
{
  "DmlApproval": {
    "Provider": "Webhook",
    "Webhook": {
      "Endpoint": "https://approval.example.com/hssqlagent/requests",
      "CallbackUrl": "https://sql-agent.example.com/api/hs-sql-agent/approvals/webhook",
      "SigningSecret": "replace-with-a-unique-secret-at-least-32-bytes"
    }
  }
}
```

Environment variables use normal ASP.NET Core configuration names, for example:

```text
DmlApproval__Provider=Webhook
DmlApproval__Webhook__Endpoint=https://approval.example.com/hssqlagent/requests
DmlApproval__Webhook__CallbackUrl=https://sql-agent.example.com/api/hs-sql-agent/approvals/webhook
DmlApproval__Webhook__SigningSecret=replace-with-a-unique-secret-at-least-32-bytes
```

Unknown provider names fail at startup. Standard hosting intentionally owns this selector; if you need a custom `IDmlApprovalProvider`, use the modular `HsSqlAgent.Server` package instead.

## SqlCore compiler versus Host execution

`HsSqlCore.Compiler` is a driver-free compiler, not an authenticated SQL
execution service. Use `ParseScript`/`AnalyzeScript` for static inspection,
and `CompileQuery`/`CompileDml`/`CompileDdl` only within their supported
domain policies. A parsed TCL envelope is never an approval to run a transaction;
the standard Host owns atomic DML batches and independent DDL approval.

For upgrading a published 3.1.0 consumer, refer to the
[SqlCore release ABI and migration guide](https://github.com/tse-wei-chen/hs-sql-core/blob/main/src/HsSqlCore.Compiler/RELEASE-COMPATIBILITY.md)
before using any develop-only analysis fields.

## Embed in an existing ASP.NET Core application (develop)

See the [runnable Embedded Host sample](https://github.com/tse-wei-chen/hs-sql-agent/tree/develop/backend/samples/EmbeddedHost) for a complete .NET 10 project, safe local configuration and host-policy example. The sample and API are unreleased develop functionality.

Reuse the same protected configuration as the standard host, with a dedicated Admin Store and an explicit public MCP endpoint, for example `Mcp:PublicEndpoint=https://example.com/sql-agent/mcp`:

```csharp
using HsSqlAgent.Hosting;

var builder = WebApplication.CreateBuilder(args);
// Configure the host and its protected settings.
builder.AddHsSqlAgentEmbeddedHost("/sql-agent");

var app = builder.Build();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseHsSqlAgentEmbeddedHost();
app.MapControllers(); // Host retains ownership of MVC endpoint mapping.
app.Run();
```

The built-in identity mode uses the configured JWT secret and optional OIDC, with mount-scoped HttpOnly, Secure, SameSite=Strict browser cookies. The packaged UI exchanges a rotating, refresh-only cookie for a short-lived Access Token held only in memory. It exchanges on App initialization and eligible access-token failures; only safe reads are automatically retried. The refresh cookie is never an ordinary business API credential. The explicit Bearer API remains available by default. Configure `Authentication:BrowserSessionIdleMinutes` (30), `Authentication:BrowserSessionAbsoluteHours` (12), and `Authentication:BrowserRememberMeDays` (30) as needed; both absolute lifetimes are capped by the configured refresh validity. Remember Me does not bypass request-idle expiry. Use HTTPS, persist Data Protection keys and the Admin Store, and configure the same authorized state across replicas. See the [deployment browser contract](../../../../deploy/README.md#browser-authentication-and-tls) and [Bearer cutover guide](../../../../docs/bearer-session-cutover.md).
Alternatively, register your own browser authentication and a named canonical
permission policy, then use
`builder.AddHsSqlAgentEmbeddedHost("/sql-agent", hostAuthorizationPolicy: "SqlAgentAdmin")`.
The policy must evaluate `HsSqlAgentPermissionResource` (see the Server README);
a host login alone must not grant every database operation. This mode does not
register built-in identity or require its JWT secret. MCP still requires its
own scoped machine key.

For a trusted external PathBase, pass `externalPathBase: "/gateway"` and use the
public MCP URL `https://example.com/gateway/sql-agent/mcp`. Restore PathBase before
routing and authentication; the host must configure trusted proxies and public
scheme/authority. See the Server README for OIDC and SMTP callback configuration.
The public endpoint must match the mount even in Development.

The embedded preset does not register global exception handling, telemetry or
map unrelated host controllers. Keep the host's web-compatible MVC JSON contract
for the packaged UI. MCP Elicitation remains the default. Webhook is supported
by both embedded identity modes; the callback uses a dedicated machine route,
outside the browser Admin API, under the same public mount.

For example, with `/sql-agent` and external PathBase `/gateway`:

```json
{
  "DmlApproval": {
    "Provider": "Webhook",
    "Webhook": {
      "Endpoint": "https://approval.example.com/hssqlagent/requests",
      "CallbackUrl": "https://example.com/gateway/sql-agent/webhooks/approvals",
      "SigningSecret": "<unique secret from protected configuration>"
    }
  }
}
```

The callback URL must have the exact public mount plus `/webhooks/approvals`
(no query, fragment or user information); without external PathBase use
`https://example.com/sql-agent/webhooks/approvals`. The POST endpoint does not
require a browser session: the existing HMAC, timestamp, body limits and
durable approval fingerprint/state checks authenticate and authorize the
machine completion. No Admin API CSRF exception is added, and MCP keys remain
independent. Use HTTPS and a separate stable signing secret. Host routing and
proxy configuration must expose only the declared mount. The standalone
callback remains `/api/hs-sql-agent/approvals/webhook`; custom approval
integrations still use modular Server composition.

## Modular alternative

For an existing ASP.NET Core application that wants to keep its own authentication, authorization, frontend, exception handling, telemetry, or approval composition:

```bash
dotnet add package HsSqlAgent.Server
```

Then opt into only the capabilities you need with the `AddHsSqlAgent*` modular APIs. Optional integrations such as `HsSqlAgent.Approvals.Webhook` can be referenced separately.

This split keeps the library surface composable while giving Docker and batteries-included NuGet users one shared first-party composition.

For headless subpath embedding or custom capability selection, see the modular Server README's mount-path example. The existing standalone Hosting preset remains rooted at its existing paths.
