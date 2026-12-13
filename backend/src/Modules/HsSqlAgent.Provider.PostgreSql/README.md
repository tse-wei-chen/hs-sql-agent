# HsSqlAgent.Provider.PostgreSql

PostgreSQL runtime provider for HsSqlAgent. Includes the Npgsql driver, PostgreSQL SQL lowering,
connection creation, metadata discovery and provider-aware error mapping.

## Install

```bash
dotnet add package HsSqlAgent.Provider.PostgreSql
```

## Use

```csharp
using HsSqlAgent.Provider.PostgreSql;

var provider = new PostgresProvider();
const string connectionString =
    "Host=localhost;Port=5432;Database=app;Username=postgres;Password=secret";

await using var connection = provider.CreateConnection(connectionString);
await connection.OpenAsync();

var schemas = await provider.GetSchemasAsync(connectionString);
var tables = await provider.GetTablesAsync(connectionString, "public");
```

Use `HsSqlAgent.Server` instead when embedding the complete MCP server; it references this provider
automatically.

Project: https://github.com/tse-wei-chen/hs-sql-agent

## Structured connection TLS

For managed connections, set `ExtraSettings` to the JSON string `{"SslMode":"VerifyFull"}` to require the driver's native TLS and server identity verification. Provision the database's trusted CA in the HsSqlAgent runtime environment and use the certificate's matching hostname; verify deployment-specific driver certificate requirements before production. New Admin UI connections select this policy by default. Existing connections and Bootstrap/API configurations without an explicit mode retain driver defaults. `{"SslMode":"DriverDefault"}` is an explicit compatibility choice, not a verified TLS guarantee. Changing a saved transport setting requires the replacement database credential. Raw driver connection strings remain caller-managed.
