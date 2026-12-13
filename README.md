# hs-sql-agent

> **Give AI access to your data, not unlimited access to your database.**

<img width="1000" height="500" alt="coverImage" src="https://github.com/user-attachments/assets/e317cee2-7bf3-4b11-94b9-4fdeedb29689" />

[![License: Apache 2.0](https://img.shields.io/badge/license-Apache--2.0-green?logo=apache)](https://github.com/tse-wei-chen/hs-sql-agent/blob/main/LICENSE) [![Docker](https://github.com/tse-wei-chen/hs-sql-agent/actions/workflows/docker-publish.yml/badge.svg?event=release)](https://github.com/tse-wei-chen/hs-sql-agent/actions/workflows/docker-publish.yml) [![NuGet](https://img.shields.io/badge/NuGet-Install-0956cc?logo=nuget)](https://www.nuget.org/packages/HsSqlAgent.Hosting) [![CodeQL Advanced](https://github.com/tse-wei-chen/hs-sql-agent/actions/workflows/codeql.yml/badge.svg?event=release)](https://github.com/tse-wei-chen/hs-sql-agent/actions/workflows/codeql.yml) [![Tests](https://github.com/tse-wei-chen/hs-sql-agent/actions/workflows/test.yml/badge.svg)](https://github.com/tse-wei-chen/hs-sql-agent/actions/workflows/test.yml)

`hs-sql-agent` is an open-source **AI database gateway** for MCP clients and existing applications. Connect your database, publish trusted SQL as reusable AI tools, and control what agents can read or change — without building a new MCP server for every operation.

| What you want to do | Start here |
| --- | --- |
| **Connect** — Let an AI client explore schemas and run scoped read-only queries. | [Quick Start](#quick-start) · [MCP client setup](#use-with-an-mcp-client) |
| **Build** — Turn an engineer-defined SQL template into a typed MCP tool with test, publish and revision management. | [Publish SQL as an MCP tool](#publish-sql-as-an-mcp-tool) |
| **Govern** — Restrict database, table and tool access; preview and approve supported data mutations before commit. | [Security boundaries](#security-deployment-boundaries-31) · [Safe DML](https://sql-agent.net/en/docs/sql-compiler/safe-dml) |
| **Integrate** — Embed the gateway in ASP.NET Core or run it as a standalone service. | [Use from .NET](#use-from-net) |

Supports **PostgreSQL, MySQL, SQL Server, Oracle, SQLite, and Firebird**. Raw SQL and published tools share the fail-closed compiler, access policies, runtime limits and audit trail. New keys start with four read/query tools; writes and custom tools require explicit grants. Database-level least privilege and supported SQL semantics remain essential.

> **Upgrading from v2.x?** See the [documentation website](https://sql-agent.net/en/docs/) for breaking approval-store contracts, Redis key changes, Pending approvals and safe deployment requirements.

> **Secret protection breaking change:** configure three independent protection keys and re-enter existing DB passwords. Read the [documentation website](https://sql-agent.net/en/docs/) before deploying.

## Publish SQL as an MCP tool

Instead of teaching the model to regenerate the same query every time, define the SQL shape once:

```sql
SELECT id, total, status
FROM orders
WHERE customer_id = {{ customerId }}
  AND status = {{ status }}
```

Declare `customerId` and `status` in **Workspace → Custom Tools**, test the draft, then publish it. hs-sql-agent exposes the published definition to MCP clients as a named tool with a generated JSON input schema.

The agent sees a contract conceptually like:

```text
get_customer_orders(
  customerId: number,
  status: string
)
```

The SQL template stays engineer-defined. Placeholders are value parameters only; identifiers and arbitrary SQL fragments cannot be injected through them.

Published custom tools can be **Query** or **DML** tools. Query tools use the same typed compiler and access-policy path as built-in SQL execution. DML tools use the same preview → approval → revalidation → commit protocol, including atomic multi-statement transactions.

## Why hs-sql-agent?

- **SQL-to-MCP Custom Tools** — Turn engineer-reviewed SQL templates into discoverable MCP tools with typed parameters, descriptions, draft/test/publish lifecycle, revisions, rollback, and database binding.
- **Fail-closed SQL compiler** — Unsupported or unproven syntax is rejected instead of being silently rewritten with different semantics.
- **Closed F# compiler core** — SQL enters a closed discriminated-union AST and advances through unforgeable `parsed → bound → canonical → validated → executable` compiler stages.
- **Six database providers** — PostgreSQL, MySQL, SQL Server, Oracle, SQLite, and Firebird with provider-aware validation and lowering.
- **Safe DML** — Read-only impact preview, one-time approval challenge, commit-time row-set revalidation, and explicit human approval through MCP Elicitation or an approval provider.
- **Governed access** — Per-key database binding, table whitelisting, rate limits, execution limits, roles, policies, and audit records.
- **Flexible hosting** — Run the packaged server and Admin UI, use the standard ASP.NET Core host, or compose advanced integrations from modular capabilities.
- **Production observability** — Prometheus metrics, OpenTelemetry/OTLP, audit retention, and webhook/SIEM delivery.

SQL support is intentionally bounded by proven semantics. See the [SQL Support Reference](https://sql-agent.net/en/docs/sql-compiler/sql-support) for the current contract.

## Security deployment boundaries (3.1)

**Query-only MCP permissions are not equivalent to database-level read-only access.**
Deploy each database target using a dedicated, least-privileged DB principal with
SELECT access only to the intended relations, and deny untrusted native
UDF/routine EXECUTE, external I/O, elevated definer/impersonation roles and
cross-database access. The typed F# compiler and Host connection-local read-only
fences provide additional protections but cannot sandbox arbitrary native code,
external callbacks or separate connections. SQLite embedding hosts must not
register write-capable callbacks on Query handles. See the
six-provider Query security deployment contract
for required DB identities, explicit unsupported routine effects, and physical
security test boundaries.

**Distributed SQL admission:** `MaxConcurrentSql` bounds admitted operations,
not all physical database sessions or driver pools. Redis-backed
`SqlConcurrency` requires `FailureMode=FailClosed`; `FailOpen` is refused
at registration and never grants an unfenced SQL lease even via legacy direct
construction. The current Redis TTL sorted-set lease is supported against
a single authoritative standalone Redis primary. Redis Sentinel, Cluster,
multi-endpoint failover, split-brain fencing and a global physical pool ceiling
are **not supported as strong consistency guarantees**; the standard host
rejects explicitly configured Sentinel/multi-endpoint SQL coordination.
The real two-primary Testcontainers counterexample is recorded in the
physical evidence matrix.

**DML uncertainty:** a lost native COMMIT/ROLLBACK acknowledgement is not
proof of success or failure. An `outcome_unknown` response is non-retryable;
preserve the approval request ID and reconcile durable DB state before any
new approval. Do not automatically replay.

## SQL capability and release compatibility

**Parsing, analysis, compilation, and Host execution are separate authorities.**
`ParseScript` and `AnalyzeScript` do not permit SQL execution or authorize
DML/DDL. The existing `execute_dml_sql` supports approved, Host-owned atomic
DML-only batches; caller `BEGIN`/`COMMIT` scripts remain disallowed. DDL
uses a separate feature gate and approval contract.

For upgrades from the published **3.1.0** NuGet packages to unreleased `develop`
changes, follow the [SqlCore ABI/migration and benchmark evidence guide](backend/src/Modules/HsSqlAgent.SqlCore/RELEASE-COMPATIBILITY.md).
The new PR CI compares the actual published SqlCore 3.1.0 binary package,
not just the immediately preceding commit; passing develop CI never publishes a release.

## Quick Start

For a **fresh standalone Docker installation** of this unreleased develop source (Bash, OpenSSL and Docker Compose required), run from the repository root:

```bash
bash scripts/init-env.sh
# Linux Docker host, fresh data directory only:
sudo install -d -m 0700 -o 1654 -g 1654 data
docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build
```

Ordinary settings live in the generated `appsettings.json`; the private `.env` contains only five independent secrets. For a compatible released image, set `HSSQLAGENT_IMAGE` to its explicit versioned tag and run `docker compose up -d` without the build overlay. Older published images do not support this named configuration contract.

The image runs as UID/GID 1654 by default. Prepare application bind-mount ownership and secret access before startup; see the [non-root migration instructions](deploy/README.md#non-root-runtime-and-existing-data). Back up keys and reuse them across restarts. Initialization refuses to overwrite existing configuration or create secrets over the default persisted Admin Store. **Existing legacy deployments must not rerun initialization or replace their configuration blindly.** See [deployment and migration instructions](deploy/README.md) for legacy Compose compatibility, distributed installation, and secret handling.

Open the Admin UI at <http://localhost:8080>. Follow **Get started** on the dashboard to register a database, configure the MCP endpoint, issue a scoped key and connect your first client. A registered database or authenticated MCP request is not proof of successful SQL execution; test the connection and run a read-only query. For network-exposed or multi-node deployments, configure appropriate access controls, TLS, and protected shared secrets before exposing the service.

For production settings and deployment options, use the [Configuration Reference](https://sql-agent.net/en/docs/operations/configuration) and [Deployment Guide](https://sql-agent.net/en/docs/operations/deployment).

### Try with sample data (local demo)

No database server or existing connection required. With Bash, OpenSSL, SQLite CLI (`sqlite3`) and Docker Compose installed, run from the repository root:

```bash
bash scripts/init-demo.sh
sudo chown 1654:1654 .demo/data
sudo chgrp 1654 .demo/sample .demo/sample/demo.db
chmod 750 .demo/sample
chmod 640 .demo/sample/demo.db
docker compose -f docker-compose.demo.yml up -d --build
```

Open <http://localhost:8081>, create your local administrator account, and select the pre-registered **Demo Sales** database when issuing an MCP key. Keep the four default read-only tools selected. Copy the generated client configuration and ask your AI client to list the tables or summarize paid orders. The fictional dataset has customers, products, orders and order items.

For a first Custom Tool, create a Query tool named `get_customer_orders`, bound to Demo Sales, with an integer `customerId` parameter and the following SQL template:

```sql
SELECT id, total_cents, status
FROM orders
WHERE customer_id = {{ customerId }}
```

Test with customerId = 1, then publish and explicitly grant the new tool to your MCP key. The sample data is read-only; it is not a DML approval demo.

Demo Compose builds the repository's current source. It listens on loopback port 8081 and keeps its own Admin Store, sample database and independent keys in gitignored `.demo/`. The normal Docker deployment is not modified. Stop or restart using:

```bash
docker compose -f docker-compose.demo.yml down
docker compose -f docker-compose.demo.yml up -d
```

Do not re-run initialization to rotate keys; it refuses an existing demo directory. Do not expose this local trial publicly or connect production data to it.

## Use with an MCP client

Set `MCP_PUBLIC_ENDPOINT` to the externally reachable MCP URL, including `/mcp`, before issuing production keys.

Then open **Workspace → MCP Keys** in the Admin UI and issue a key. The one-time **Save and connect** dialog generates ready-to-paste configuration for **Claude Desktop, Cursor, Visual Studio Code, and generic Streamable HTTP clients**.

New API-issued MCP keys default to the four read/query tools (`get_schemas`, `get_tables`, `get_columns`, `execute_query_sql`); DML, DDL and published Custom Tools must be explicitly selected. Existing legacy keys with empty tool grants can still have unrestricted Custom Tool access until an administrator edits them. Audit and restrict such keys during upgrades.

The plaintext secret is shown only once. See [MCP Client Onboarding](https://sql-agent.net/en/docs/mcp/client-onboarding) for client setup, compatibility, and DML Elicitation requirements.

## Automate the Admin API

Integrations can issue a **Management API Key** in the Admin UI and use the existing `/api` endpoints without an interactive login:

```http
X-API-Key: hsa_mgmt_<secret>
```

Management API Keys are independent from MCP access keys (`/mcp`) and human JWT sessions. The key's explicitly granted canonical permissions determine which management actions are allowed; it is not an SQL row-level or tenant-isolation mechanism. See the [Management API Keys guide](https://sql-agent.net/en/docs/integration/management-api-keys) for lifecycle, security boundaries, and integration examples.

## Use from .NET

For the same batteries-included composition as the official Docker host, install `HsSqlAgent.Hosting`:

```bash
dotnet add package HsSqlAgent.Hosting
```

```csharp
using HsSqlAgent.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.AddHsSqlAgentStandardHost();

var app = builder.Build();
app.UseHsSqlAgentStandardHost();

await app.RunAsync();
```

On unreleased `develop`, use `AddHsSqlAgentEmbeddedHost` to mount the complete Admin UI, API and MCP beneath an existing application, with built-in identity or a host-owned canonical permission policy. See the [runnable Embedded Host sample](backend/samples/EmbeddedHost/README.md) for configuration and middleware ordering.

Use `HsSqlAgent.Server` directly when you need custom approval providers, UI, or individual capability composition.

See the [ASP.NET Core Integration Guide](https://sql-agent.net/en/docs/integration/aspnet-core) and the [`HsSqlAgent.Hosting` package README](backend/src/Modules/HsSqlAgent.Hosting/README.md) for the full integration contract.

## How SQL execution works

1. Authenticate the MCP key and establish its database, table, tool, and execution-policy scope.
2. For Custom Tools, resolve the published definition and render declared value parameters into the engineer-defined SQL template.
3. Parse SQL into the closed compiler model and bind source semantics.
4. Normalize and validate syntax, semantics, capabilities, and policy.
5. Render only an executable typestate into provider-specific SQL and parameters.
6. Execute within configured runtime limits.

The compiler core is provider-driver-free: parsing, validation, normalization, capability proof, lowering, and rendering are kept separate from database drivers and runtime execution.

For DML, hs-sql-agent first builds a read-only impact preview, binds approval to the validated plan and matched row set, requires explicit human approval, and revalidates inside the commit transaction before applying the mutation.

Custom SQL tools pass through the same compiler, access policy, and execution limits as built-in tools.

## SQL Execution Flow

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="miscellaneous/diagram-black.png">
  <source media="(prefers-color-scheme: light)" srcset="miscellaneous/diagram-light.png">
  <img alt="SQL Execution Flow" src="miscellaneous/diagram-light.png">
</picture>

### DML Approval Prompt

<img width="1199" height="890" alt="dml-approval-prompt" src="https://github.com/user-attachments/assets/ebd40519-e0b3-43d6-9e83-24238f3c00d6" />

## Documentation

The documentation site is the source of truth for detailed configuration, integration, SQL capability, security, and operations guidance:

- [Documentation Home](https://sql-agent.net/en/docs/)
- [Quick Start](https://sql-agent.net/en/docs/getting-started/quick-start)
- [Custom Tools](https://sql-agent.net/en/docs/administration/custom-tools)
- [ASP.NET Core Integration](https://sql-agent.net/en/docs/integration/aspnet-core)
- [SQL Support Reference](https://sql-agent.net/en/docs/sql-compiler/sql-support)
- [Security Overview](https://sql-agent.net/en/docs/security/overview)

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) and the [Architecture and Contribution Flow](https://sql-agent.net/en/docs/development/architecture).

## License

[Apache License 2.0](LICENSE)
