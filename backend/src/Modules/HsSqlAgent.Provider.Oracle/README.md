# HsSqlAgent.Provider.Oracle

Oracle Database runtime provider for HsSqlAgent. Includes Oracle.ManagedDataAccess.Core, Oracle SQL
lowering, connection creation, metadata discovery and provider-aware error mapping.

## Install

```bash
dotnet add package HsSqlAgent.Provider.Oracle
```

## Use

```csharp
using HsSqlAgent.Provider.Oracle;

var provider = new OracleProvider();
const string connectionString =
    "User Id=app;Password=secret;Data Source=localhost:1521/FREEPDB1";

await using var connection = provider.CreateConnection(connectionString);
await connection.OpenAsync();

var schemas = await provider.GetSchemasAsync(connectionString);
var tables = await provider.GetTablesAsync(connectionString, "APP");
```

Use `HsSqlAgent.Server` instead when embedding the complete MCP server; it references this provider
automatically.

Project: https://github.com/tse-wei-chen/hs-sql-agent

## Managed transport

Set `ExtraSettings` to `{"OracleTls":"Tcps"}` to construct a TCPS-only Oracle Net descriptor with `SSL_SERVER_DN_MATCH=YES`. This structured mode accepts DNS/IPv4 host and simple service name, with a default port of 2484. Configure the actual TCPS listener and trusted CA/wallet on the deployment host. Oracle DN matching rules depend on driver/server configuration and version; this is not a claim of full DN pinning or generic VerifyFull equivalence. Verify both listener and database identity in the deployment. Arbitrary descriptors, IPv6 literals, full certificate DN and wallet paths are outside this structured profile; direct caller-owned connection strings remain available. Existing omissions and explicit `{"OracleTls":"DriverDefault"}` preserve legacy Easy Connect behavior. New Admin forms select TCPS; saved transport changes require replacement credentials.
