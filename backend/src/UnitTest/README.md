# Backend test suites: ownership, layout, and verification

This is a map for the backend xUnit projects. It is intentionally separate from the
SQL syntax corpus contract at [SqlAgent.Test/SyntaxCorpus/README.md](SqlAgent.Test/SyntaxCorpus/README.md).

## Where a test belongs

| Project | Scope | CI owner |
| --- | --- | --- |
| `SqlAgent.Test` | F# SqlCore compiler, six dialects, grammar/capabilities, DML coordinators and live compiler/provider parity | `sqlagent-test`, `sqlagent-test-rest`, `sqlagent-syntax-matrix`, provider-specific jobs |
| `SqlAgent.Provider.Integration.Test` | Six-provider strategy/metadata/query execution, native TLS/TCPS/WireCrypt fixtures and their coverage contract | `sqlagent-test-rest` |
| `HsSqlAgent.Server.Test` | MCP/Host authorization, DML approvals/resume, DDL execution, HTTP/runtime and resource boundaries | `server-test`, `redis-approval-integration`, provider-specific DDL jobs |
| `Admin.Test` | Admin persistence, policies, lifecycle, migrations | `admin-test` |
| `Auth.Test` | Auth/session/role/token behavior | `auth-test` |
| `Infrastructure.Test` | Infrastructure adapters | `infrastructure-test` |
| `Common.Test` | Shared contracts, crypto envelope/context binding, connection option whitelist and built-in MCP tool defaults | `common-test` |

## Real execution evidence and bounded coverage baseline

The `common-test`, `infrastructure-test`, `auth-test` and `admin-test` jobs
run actual xUnit tests and collect both **TRX test counts** and **Coverlet
Cobertura source-line coverage**. Each job uploads its own
`test-evidence-<job>` Actions artifact containing `run.trx`, a
timestamped `coverage.cobertura.*.xml` and a parsed `summary.json`.

The fail-closed **.NET 10 C#** tool
`backend/tools/HsSqlAgent.TestGovernance` rejects missing or ambiguous
reports, zero-test/skip-only suites, failed tests and zero measurable
production lines. It also checks that **every** backend test project has a
`dotnet test --project` invocation in CI, rejects placeholder
`Assert.True(true)` assertions, and prevents legacy flat test directories.
Its contract is covered by actual xUnit tests in
`Infrastructure.Test/TestGovernanceContractsTests.cs`; no Python runtime is
needed for these gates.

**Coverage numbers are intentionally limited to those four instrumented
offline suites.** They are *not* combined across filtered SQL jobs, do not
include physical database integrations, and are **not the total solution
coverage**. The native `HsSqlAgent.TestGovernance sql-corpus` command measures observed SQL
grammar corpus contracts, **not CLR/F# line or branch coverage**. Never
treat a syntax case count as execution coverage. Full CI remains the owner of
provider parity, approvals, SQL grammar and resource/proof tests.


All repository-owned CI proof tools now use .NET 10/C#, including deep
SQL depth/projection/resource validation and the paired SqlCore benchmark
reports. The `infrastructure-test` job refuses new tracked `.py` files
or Python interpreter/heredoc calls in GitHub Actions. See Issue #569.

To inspect an actual baseline, open the `Tests` workflow run, then its four
`test-evidence-*` artifacts and the GitHub Step Summary. Missing artifacts or
zero completed tests are regressions, even if a project compiles.

## SqlAgent.Test/Services/

The previous flat directory held **450 C# files**. All files were moved *byte-for-byte*
into domain directories; existing namespace `SqlAgent.Test.Services` and xUnit
`FullyQualifiedName` identity have been intentionally preserved.

- `Compiler/ParsingAndBinding`: parsing, lexical, identifier, AST, binding and schema checks.
- `Compiler/Safety`: compiler resource limits, diagnostics, evidence and semantic-drift guards.
- `Compiler/Capabilities`: provider-independent capability proof and SQL semantics.
- `Compiler/Dml`, `Compiler/Ddl`: mutation and schema compiler contracts.
- `Compiler/Dialects/{Postgres,MySql,SqlServer,Sqlite,Oracle,Firebird}`: dialect compiler contracts.
- `SqlCore/Dialects/<provider>/{Contracts,Live}`: provider-specific compilation proof vs physical/live parity.
- `SqlCore/{Scripts,Transactions,Schema,Query,Contracts,Live}`: cross-provider and pipeline contracts.
- `Grammar/{Positive,NegativeAndStress}`: grammar matrices, fuzzing and fail-closed syntax contracts.
- `Dml/{Approvals,Execution,Grammar,SchemaProof}`: approval and transaction coordinators, evidence and policy.
- `Providers`, `Query`, `Misc`: providers and supporting service contracts.

The grammar and script JSON sources stay in `SyntaxCorpus/` and `ScriptCorpus/`,
and their csproj copy/embed rules are unchanged.

## SqlAgent.Provider.Integration.Test

The six strategy implementations and their shared harness/coverage guard, plus five physical driver transport suites, are now an independent project. Their existing `SqlAgent.Test.Strategies` and `SqlAgent.Test.Providers` namespaces remain unchanged. All 14 C# files are moved byte-for-byte. The original `SqlAgent.Test` no longer compiles these suites. Test-only global aliases and certificate generation are linked as source, not as a dependency on the old test assembly. The existing `sqlagent-test-rest` runner executes only the independent provider integration project for both TFMs sequentially. The remaining offline SqlAgent.Test shard runs in `sqlagent-syntax-matrix` using its already-built assemblies; no extra Oracle concurrency or runner is introduced. Other compiler/live and Server integration tests remain in their current projects.

## HsSqlAgent.Server.Test/Services/

The previous flat directory held **56 C# files**. Source namespaces and test names
were retained for all moved files.

- `Dml/{Approvals,Runtime}`: identities, durable approvals, Redis, replay and actual DML runtime.
- `Ddl/{Postgres,MySql,SqlServer,Sqlite,Oracle,Firebird}`: independent, provider-specific DDL execution.
- `SqlBoundary`: negative syntax and table-policy boundary matrices, including shared test support.
- `Query`: typed Query compiler/host boundary.
- `Operations`: throttling, metrics, health and resource limits.
- `Infrastructure`: supporting service integration.

MCP tool entry-point contract tests already live under `Tools/`; authorization
handler tests remain under `Authorization/`.

## How to add tests

1. Select the **behavior owner** first: SqlCore compilation or Host execution. Keep
   authentication/approval bypass tests in Host, even when SQL looks like a compiler case.
2. Choose a domain subdirectory. The CI layout guard rejects new `Services/*.cs`
   flat files for these two larger projects. Do not introduce another catch-all directory.
3. Keep the existing test class's namespace unless a deliberate migration updates all
   CI `FullyQualifiedName` filters. Do not change test identity during a folder-only move.
4. For language expansion, add positive and negative grammar cases and update corpus
   contracts rather than silently adjusting an existing floor. For injection, prove
   database **non-execution** and retain positive parameterized-literal cases.
5. Distinguish fast offline compiler tests from true database/provider parity. Real
   DB tests must state their fixture requirements and should not be accidentally pulled
   into a fast CI job. Do not use `Skip` to hide failing security contracts.

### Commands

```bash
dotnet run --framework net10.0 --project backend/tools/HsSqlAgent.TestGovernance -- layout --root .
dotnet run --framework net10.0 --project backend/tools/HsSqlAgent.TestGovernance -- audit --root .
dotnet test --project backend/src/UnitTest/Infrastructure.Test/Infrastructure.Test.csproj
dotnet test --project backend/src/UnitTest/HsSqlAgent.Server.Test/HsSqlAgent.Server.Test.csproj
dotnet test --project backend/src/UnitTest/SqlAgent.Test/SqlAgent.Test.csproj
dotnet test --project backend/src/UnitTest/SqlAgent.Provider.Integration.Test/SqlAgent.Provider.Integration.Test.csproj
```

The canonical CI runner and provider exclusions are in
[.github/workflows/test.yml](../../../.github/workflows/test.yml).
Run the relevant provider-specific jobs as well; the two simple `dotnet test`
commands alone are not a replacement for the full CI matrix.

## Follow-up decomposition (not part of the folder-only migration)

- Move the 115 KB SQL Server composite CTE live-proof test into **focused proof
  fixtures** with shared container setup; split scenarios by proof invariant.
- Decompose the ~69 KB durable DML approval lifecycle test into pending, resume,
  replay, and crash/reconciliation suites while retaining one-time consumption evidence.
- Consolidate repeated provider factory/connection setup only where assertions remain
  transparent; avoid generic test helpers hiding the SQL, expected diagnostic stage, or
  physical database evidence.
- Review the ~87 KB strategy test class separately. This PR does not change fixture
  disposal, concurrency, xUnit collections, namespaces, or test behavior.

Provider-specific live proofs belong to their concrete provider test class, not an inherited `[Fact]` that returns without asserting on other engines. The Oracle DDL-lock proof runs once per TFM in `OracleStrategyTests`, retaining its physical contender lock, rollback and zero-row assertions; the five prior non-Oracle early returns were not executed proof. Do not count them as coverage.

### Shared PostgreSQL 16 DDL/DML fixture lifetime

The ten consumers of `PostgresDdlLiveFixture` use `PostgresDdlLiveCollection`, an xUnit collection fixture. One container is initialized and disposed per test process (one for each TFM in CI), rather than one per test class. The existing GUID-named schemas and `finally` cleanup isolate each scenario, and collection members run serially. Separate migration, TLS, fault injection and other incompatible fixtures retain their own instances. No test body, physical SQL assertion, provider image or filter changes. Compare the existing default Server shard case count and actual container logs before judging elapsed-time improvement.
