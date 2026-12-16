# hs-sql-agent

> Give AI access to your data, not unlimited access to your database.

<img width="1000" height="500" alt="hs-sql-agent cover" src="https://github.com/user-attachments/assets/e317cee2-7bf3-4b11-94b9-4fdeedb29689" />

[![License: Apache 2.0](https://img.shields.io/badge/license-Apache--2.0-green?logo=apache)](LICENSE) [![Tests](https://github.com/tse-wei-chen/hs-sql-agent/actions/workflows/test.yml/badge.svg)](https://github.com/tse-wei-chen/hs-sql-agent/actions/workflows/test.yml) [![Docker](https://github.com/tse-wei-chen/hs-sql-agent/actions/workflows/docker-publish.yml/badge.svg?event=release)](https://github.com/tse-wei-chen/hs-sql-agent/actions/workflows/docker-publish.yml) [![NuGet](https://img.shields.io/badge/NuGet-Install-0956cc?logo=nuget)](https://www.nuget.org/packages/HsSqlAgent.Hosting)

hs-sql-agent is an open-source database gateway for AI applications and MCP clients. Connect a database, control which operations each client can use, and publish reviewed SQL as reusable tools.

It supports **PostgreSQL, MySQL, SQL Server, Oracle, SQLite, and Firebird**. Run it as a standalone service with an Admin UI, or integrate it into an ASP.NET Core application.

- **Explore data:** let MCP clients inspect schemas and run queries within their granted scope.
- **Publish tools:** turn SQL templates into named MCP tools with typed inputs, testing, and revision management.
- **Control changes:** preview and approve supported DML before it is committed.
- **Manage access:** configure database and table access, tool grants, execution limits, and audit records.

## Quick start

For a fresh standalone installation built from this source, install Bash, OpenSSL, and Docker Compose, then run from the repository root:

```bash
bash scripts/init-env.sh
# Linux Docker host, fresh data directory only:
sudo install -d -m 0700 -o 1654 -g 1654 data
docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build
```

Open <http://localhost:8080> and follow **Get started** to register a database, configure the MCP endpoint, and issue a scoped key. Test the database connection and run a read-only query to verify it works.

The generated `appsettings.json` contains ordinary settings; `.env` contains five independent secrets. Back up the secrets and reuse them across restarts. The container runs as UID/GID 1654, so bind mounts must be accessible to that identity. For an existing installation, **do not rerun initialization or replace its configuration blindly**; see the [deployment and migration guide](deploy/README.md).

For a compatible released image, set `HSSQLAGENT_IMAGE` to an explicit versioned tag and use `docker compose up -d` without the build overlay. Older images may not support this configuration contract. For network-exposed deployments, configure access controls, TLS, and protected secrets before exposing the service.

### Try the sample database

The local demo uses fictional sales data and does not require a database server. Install Bash, OpenSSL, the SQLite CLI (`sqlite3`), and Docker Compose, then run:

```bash
bash scripts/init-demo.sh
sudo chown 1654:1654 .demo/data
sudo chgrp 1654 .demo/sample .demo/sample/demo.db
chmod 750 .demo/sample
chmod 640 .demo/sample/demo.db
docker compose -f docker-compose.demo.yml up -d --build
```

Open <http://localhost:8081>, create an administrator account, and select **Demo Sales** when issuing an MCP key. Keep the four default read-only tools selected, copy the client configuration, and ask your client to list the tables or summarize paid orders.

The demo builds the current source, listens on loopback, and stores its own data and keys in the gitignored `.demo/` directory. It is intended for local use with sample data. Stop it with `docker compose -f docker-compose.demo.yml down`; restart it with `docker compose -f docker-compose.demo.yml up -d`. Initialization refuses to overwrite an existing demo directory.

## Connect an MCP client

In **Workspace → MCP Keys**, issue a key and copy the configuration from the one-time **Save and connect** dialog. It provides configurations for Claude Desktop, Cursor, Visual Studio Code, and generic Streamable HTTP clients. Set `MCP_PUBLIC_ENDPOINT` to the externally reachable URL, including `/mcp`, before issuing production keys.

New API-issued keys default to four read/query tools: `get_schemas`, `get_tables`, `get_columns`, and `execute_query_sql`. DML, DDL, and Custom Tools require explicit grants. The plaintext key is shown only once. See [MCP client onboarding](https://sql-agent.net/en/docs/mcp/client-onboarding) for setup and compatibility.

## Publish SQL as an MCP tool

Define a query once instead of asking an agent to generate it repeatedly:

```sql
SELECT id, total_cents, status
FROM orders
WHERE customer_id = {{ customerId }}
```

In **Workspace → Custom Tools**, create a Query tool named `get_customer_orders`, bind it to the Demo Sales database, and declare an integer `customerId` parameter. Test it with `customerId = 1`, publish it, and grant the tool to your MCP key. Clients can then discover and call it with a typed input schema.

Placeholders represent values, not identifiers or arbitrary SQL fragments. Custom Tools can also perform supported DML and follow the same policy and approval path as built-in execution. See the [Custom Tools guide](https://sql-agent.net/en/docs/administration/custom-tools).

## Security and approvals

SQL passes through a fail-closed compiler, access policies, and runtime limits. Unsupported or unproven SQL is rejected; consult the [SQL support reference](https://sql-agent.net/en/docs/sql-compiler/sql-support) for supported semantics.

For DML, the service creates a read-only impact preview and an approval challenge. An approved operation is revalidated before commit; a pending approval does not commit a mutation. The standard host supports MCP Elicitation or a webhook, while modular hosts can provide their own approval provider. DDL has a separate grant and approval contract.

**Use a dedicated, least-privileged database principal.** Query-only MCP permissions are not a substitute for database-level read-only access. Restrict native routines, external I/O, elevated roles, and cross-database access as appropriate; SQLite embedding hosts must not register write-capable callbacks on Query handles.

If a commit or rollback returns `outcome_unknown`, do not automatically retry. Preserve the approval request ID and reconcile database state before requesting a new approval. Distributed SQL admission has additional Redis topology limitations; see the [deployment guide](deploy/README.md) and [server contracts](backend/src/Modules/HsSqlAgent.Server/README.md).

## Integrate with .NET

Install the standard host package:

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

For embedding in an existing application, see the [Embedded Host sample](backend/samples/EmbeddedHost/README.md). Use `HsSqlAgent.Server` for modular composition or a custom approval provider. See the [ASP.NET Core integration guide](https://sql-agent.net/en/docs/integration/aspnet-core) for configuration.

To automate administration, issue a Management API Key in the Admin UI and send it as `X-API-Key: hsa_mgmt_<secret>` to the `/api` endpoints. Management keys are separate from MCP keys and user sessions; see the [Management API Keys guide](https://sql-agent.net/en/docs/integration/management-api-keys).

## Documentation

- [Documentation home](https://sql-agent.net/en/docs/) and [configuration reference](https://sql-agent.net/en/docs/operations/configuration)
- [Deployment and migration](deploy/README.md) and [security overview](https://sql-agent.net/en/docs/security/overview)
- [Architecture and execution paths](docs/architecture-map.md)
- [HS SQL Core compiler and package migration](https://github.com/tse-wei-chen/hs-sql-core#upgrading-from-hssqlagentsqlcore)
- [Contributing](CONTRIBUTING.md)

Upgrading an existing deployment requires particular care with approval-store contracts, Redis keys, pending approvals, and secret protection. Configure the three independent protection keys and re-enter existing database passwords when migrating from the affected legacy configuration. Review the deployment documentation before upgrading, including grants on legacy keys that may have unrestricted Custom Tool access.

## License

[Apache License 2.0](LICENSE)
