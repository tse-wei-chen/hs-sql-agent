# AGENTS.md

## Repo Structure

- **Backend**: ASP.NET Core (net10.0) in `backend/src/`. Main entrypoint: `ToolBox/ToolBox.csproj`.
- **Frontend**: Nuxt 4 (pnpm) in `frontend/`. Source dir is `app/` (not default `app.vue` root).
- **Storage**: Admin/Auth persistence is configured through the host Admin store; inspect the selected deployment configuration rather than assuming every host uses local SQLite.
- **Architecture navigation**: [Maintainer architecture map](docs/architecture-map.md) (project dependencies, MCP execution paths, security boundaries and convergence candidates).

## Commands

### Backend
```bash
# Run locally
cp backend/src/ToolBox/appsettings.Example.json backend/src/ToolBox/appsettings.json
dotnet run --project backend/src/ToolBox

# Run backend suites (requires Docker for Testcontainers; see the full CI matrix below)
dotnet test --project backend/src/UnitTest/SqlAgent.Test/SqlAgent.Test.csproj
dotnet test --project backend/src/UnitTest/SqlAgent.Provider.Integration.Test/SqlAgent.Provider.Integration.Test.csproj
dotnet test --project backend/src/UnitTest/Admin.Test/Admin.Test.csproj

# Run single test
dotnet test --project backend/src/UnitTest/SqlAgent.Provider.Integration.Test/SqlAgent.Provider.Integration.Test.csproj --filter "FullyQualifiedName~SqliteStrategyTests"
```

### Frontend
```bash
cd frontend
pnpm install   # uses pnpm@10.22.0 (enforced via packageManager field)
pnpm dev       # http://localhost:3000, proxies /api to :8080
pnpm test      # vitest with happy-dom
pnpm generate  # static build to dist/ (used in Docker)
```

See [backend test ownership](backend/src/UnitTest/README.md) and [CI](.github/workflows/test.yml) for all backend test suites and provider-specific jobs.

## Docker

```bash
cp .env.example .env   # configure HMAC_KEY, JWT_KEY and the three independent protection keys
docker compose up -d
```

Frontend is pre-built and served as static files from `ToolBox.dll`'s `wwwroot/`.

## Gotchas

- **Solution file**: `backend/hs-sql-agent.slnx` (slnx format, not classic .sln). Backend uses central package management via `Directory.Packages.props`.
- **Frontend aliases**: `@` and `~` both resolve to `frontend/app/` (see `vitest.config.ts`).
- **Testcontainers tests**: `SqlAgent.Test` and `SqlAgent.Provider.Integration.Test` spin up real DB containers (Sqlite, Postgres, MySql, SqlServer, Oracle, Firebird). Docker must be running.
- **Nuxt config**: `ssr: false`, dev proxy `/api/**` → `http://localhost:8080/api/**`.
- **Env vars**: Backend reads from both `appsettings.json` and environment variables (Docker Compose overrides).
- **`execute_dml_sql` tool signature**: Takes `string sql` from the caller. `McpServer server` and `CancellationToken cancellationToken` are injected by the MCP framework automatically (not caller-provided).

## DML approval (Human-in-the-Loop)

Built-in and published DML share TypedDmlTransactionApprovalFlow. The standard
host selects MCP Elicitation or Webhook; modular Server composition may supply
a custom approval provider. Do not assume every call waits for MCP Elicitation.

1. The runtime builds a read-only impact preview and a bound approval challenge.
2. The selected provider returns Approved, Rejected, or Pending. Pending
   requires the durable lifecycle and does not commit a mutation.
3. Approved execution refreshes policy/table access, acquires commit admission
   and revalidates the approved execution evidence before mutation.
4. An unknown commit/rollback outcome is not a proven failure and must not be
   automatically replayed.

The approval provider cannot replace target proof or authorization. DDL has a
separate grant and approval contract. See the [execution map](docs/architecture-map.md#3-mcp-execution-paths)
and [Server contracts](backend/src/Modules/HsSqlAgent.Server/README.md).
