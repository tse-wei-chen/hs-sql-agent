# HsSqlAgent.Provider.SqlServer

Microsoft SQL Server runtime provider for HsSqlAgent. Includes Microsoft.Data.SqlClient, SQL Server
lowering, connection creation, metadata discovery and provider-aware error mapping.

## Install

```bash
dotnet add package HsSqlAgent.Provider.SqlServer
```

## Use

```csharp
using HsSqlAgent.Provider.SqlServer;

var provider = new MsSqlServerProvider();
const string connectionString =
    "Server=db.example.com;Database=app;User Id=sa;Password=secret;Encrypt=True;TrustServerCertificate=False";

await using var connection = provider.CreateConnection(connectionString);
await connection.OpenAsync();

var schemas = await provider.GetSchemasAsync(connectionString);
var tables = await provider.GetTablesAsync(connectionString, "dbo");
```

Structured connection settings default to mandatory encryption and server certificate validation. Install the issuing CA on the host and use a database hostname matching the certificate. Existing explicit `Encrypt=false` or `TrustServerCertificate=true` choices remain supported for isolated development or reviewed legacy deployments; these are not secure production defaults. Invalid JSON, duplicate, unknown or non-boolean options are rejected rather than silently ignored. Direct callers supplying their own connection string retain responsibility for its TLS settings.

Use `HsSqlAgent.Server` instead when embedding the complete MCP server; it references this provider
automatically.

Project: https://github.com/tse-wei-chen/hs-sql-agent
