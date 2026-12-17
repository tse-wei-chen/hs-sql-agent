# Maintainer architecture map

Baseline inspected: `9160d5cd7f4930e63ecf127b2a700d2cbbae814d` (develop). This is a source-navigation map,
not a security certification, exhaustive call graph, or new architecture.
Update the affected sections when moving a responsibility or changing a public execution path.

## 1. Build-time ownership

Solid arrows show direct project references. Dotted arrows show the external HsSqlCore.Compiler package dependency.

```mermaid
flowchart TD
    ToolBox --> Hosting
    Hosting --> Server
    Hosting --> Common
    Hosting --> Webhook[Approvals.Webhook]
    Webhook --> ApprovalContracts[Approvals.Abstractions]
    Server --> Common
    Server --> Infrastructure
    Server --> Admin[Admin.Service]
    Server --> Auth[Auth.Service]
    Server --> Migrations[PostgresMigrations / SqliteMigrations]
    Server --> Runtime[SqlAgent.Service]
    Server -.-> Core[HsSqlCore.Compiler NuGet]
    Server --> ApprovalContracts
    Server --> Providers[Six Provider projects]
    Server --> ProviderContracts[Provider.Abstractions]
    Runtime -.-> Core
    Runtime --> Common
    Runtime --> Providers
    Runtime --> ProviderContracts
    Providers --> ProviderContracts
    ProviderContracts -.-> Core
    Infrastructure --> Common
    Admin --> Common
    Auth --> Common
    Migrations --> Admin
    Migrations --> Auth
```

| Owner | Direct project references | Start reading |
| --- | --- | --- |
| ToolBox | Hosting | [Program.cs](../backend/src/ToolBox/Program.cs) |
| Hosting | Server, Common, Approvals.Webhook | [StandardHostExtensions](../backend/src/Modules/HsSqlAgent.Hosting/HsSqlAgentStandardHostExtensions.cs) |
| Server | 15: Common, Infrastructure, Admin, Auth, both migration projects, Approvals.Abstractions, Provider.Abstractions, six Providers, SqlAgent.Service | [Server.csproj](../backend/src/Modules/HsSqlAgent.Server/HsSqlAgent.Server.csproj), [Runtime registration](../backend/src/Modules/HsSqlAgent.Server/Extensions/HsSqlAgentRuntimeServiceExtensions.cs) |
| SqlAgent.Service | Common, Provider.Abstractions, six Providers | [SqlAgent.Service.csproj](../backend/src/Modules/SqlAgent.Service/SqlAgent.Service.csproj), [Core/Execution](../backend/src/Modules/SqlAgent.Service/Core/Execution) |
| HsSqlCore.Compiler (external package) | Version pinned in [Directory.Packages.props](../backend/Directory.Packages.props) | [HsSqlCore.Compiler.fsproj](https://github.com/tse-wei-chen/hs-sql-core/blob/v0.1.0/src/HsSqlCore.Compiler/HsSqlCore.Compiler.fsproj), [Facade.fs](https://github.com/tse-wei-chen/hs-sql-core/blob/v0.1.0/src/HsSqlCore.Compiler/Facade.fs) |
| Six Providers | Provider.Abstractions (each) | [Provider.Abstractions](../backend/src/Modules/HsSqlAgent.Provider.Abstractions), [PostgreSql example](../backend/src/Modules/HsSqlAgent.Provider.PostgreSql) |
| Provider.Abstractions | None | [Provider.Abstractions.csproj](../backend/src/Modules/HsSqlAgent.Provider.Abstractions/HsSqlAgent.Provider.Abstractions.csproj) |
| Approvals.Webhook | Approvals.Abstractions | [Webhook](../backend/src/Modules/HsSqlAgent.Approvals.Webhook) |
| Admin.Service / Auth.Service / Infrastructure | Common (each) | [Admin](../backend/src/Modules/Admin.Service), [Auth](../backend/src/Modules/Auth.Service), [Infrastructure](../backend/src/Infrastructure) |
| PostgresMigrations / SqliteMigrations | Admin.Service, Auth.Service (each) | [Postgres](../backend/src/Modules/HsSqlAgent.PostgresMigrations), [SQLite](../backend/src/Modules/HsSqlAgent.SqliteMigrations) |

Common and Approvals.Abstractions have no direct project references.
The graph groups equivalent provider/migration edges and omits tests, samples
and developer tools. Server's fan-out is a review starting point, not proof
that its dependencies are unnecessary. It is also a composition boundary.
Do not introduce another assembly merely to reduce a reference count.

## 2. Host entry points and composition

- Standalone: ToolBox/Program.cs calls AddHsSqlAgentStandardHost before Build,
  then UseHsSqlAgentStandardHost; ToolBox owns standalone health endpoints and
  process shutdown settings.
- Embedded: Hosting exposes AddHsSqlAgentEmbeddedHost and
  UseHsSqlAgentEmbeddedHost. The shared AddHost registers runtime, Admin store,
  MCP, Admin API, and the selected authorization/approval composition.
  The host-authorization branch is distinct from built-in authentication.
- Modular: Server registration extensions expose the individual capabilities.
  [Hosting](../backend/src/Modules/HsSqlAgent.Hosting/README.md) and
  [Server](../backend/src/Modules/HsSqlAgent.Server/README.md) describe the
  public composition contracts.
- Configuration-only diagnostics start in ToolBox's config validate/doctor
  branch, which does not build or start the host.

Runtime, Admin Store, MCP, built-in authentication and telemetry validate their
explicit configuration before publishing the registered-feature marker. A rejected
preflight remains a rejected capability on a repeated unconfigured call; a corrected
configuration can be applied before registration succeeds. This is not a rollback
guarantee for exceptions thrown by third-party service registration.

The Redis request limiter owns a private keyed singleton connection, resolved
explicitly by its DI factory. It does not register or consume the host's unkeyed
`IConnectionMultiplexer`; the container disposes the agent-owned connection.
The existing public limiter constructor remains available for explicit composition.

## 3. MCP execution paths

The following maps start at the MCP handler, after transport processing.
They do not replace a full authentication/middleware or Admin API audit.

### Transport authentication and per-call authorization

- [McpAccessKeyAuthMiddleware](../backend/src/Modules/HsSqlAgent.Server/Middleware/McpAccessKeyAuthMiddleware.cs)
  validates the key through IMcpAccessKeyService on each authenticated request,
  builds the current database configuration and publishes request-local context.
  Its compatibility constructor does not use a cached authorization snapshot.
  CORS preflight is not an authenticated tool invocation.
- [MCP registration](../backend/src/Modules/HsSqlAgent.Server/Extensions/HsSqlAgentMcpServiceExtensions.cs)
  filters session tool discovery; discovery is not execution authorization.
  DDL discovery and invocation share SqlAgentTool.IsDdlEnabled, using the
  registered scoped tool and its injected provider runtimes. Discovery retains
  canonical provider-name matching and explicit grants; invocation separately
  requires the actor/target identity and rechecks enablement.
  Published tools are selected for the bound database.
- [McpToolRequestContext](../backend/src/Modules/HsSqlAgent.Server/Tools/McpToolRequestContext.cs)
  is the shared reader for built-in and published tool grants, table whitelist,
  database configuration and identity. Missing authorization context fails
  closed; explicitly empty lists retain the existing unrestricted semantics
  where permitted. Built-in DML requires an explicit grant and DDL retains
  its independent grant and identity gate. No values are cached between calls.
- CustomToolProxy checks the current grant and reloads the published definition
  for the bound database on invocation, not only at session discovery.
  Compiler policy, runtime admission and physical target checks remain independent.

### Built-in Query and published Custom Query

| Stage | Source and responsibility |
| --- | --- |
| Entry | [SqlAgentTool.Query.cs](../backend/src/Modules/HsSqlAgent.Server/Tools/SqlAgentTool.Query.cs): ExecuteQuerySql; configuration, tool access and input checks |
| Custom entry | [CustomToolProxy.cs](../backend/src/Modules/HsSqlAgent.Server/Tools/CustomToolProxy.cs): ExecuteCore; tool grant, database binding, published definition and [template rendering](../backend/src/Modules/HsSqlAgent.Server/Services/CustomToolSqlTemplate.cs) |
| Admission | Both handlers resolve policy/table whitelist, acquire SQL concurrency lease and link cancellation through SqlExecutionLeaseCancellation |
| Shared runtime | [TypedQueryRuntime.cs](../backend/src/Modules/HsSqlAgent.Server/Services/TypedQueryRuntime.cs): ExecuteAsync / ExecuteWithFactsAsync converge on ExecuteCoreAsync |
| Compilation | Runtime opens the target connection, captures verified runtime profile, normalizes allowed tables and compiles with or without QueryFacts |
| Physical execution | ExecuteVerifiedQueryAsync applies provider-specific execution protections; database principals and native behavior remain part of the trust boundary |
| Output | Handlers check lease cancellation before publishing results; built-in returns structured MCP results, custom serializes rows and owns its response/audit contract |

Normal runtime registration uses TypedQueryRuntime. Both MCP handlers share
its internal ExecuteWithAuditFactsAsync dispatch.
The fallback for ITypedQueryRuntime implementations without ITypedQueryRuntimeFacts
(separate inspection plus ExecuteAsync) still captures facts before execution
so failure audit retains the referenced tables. Each handler keeps its existing
lease lifetime, final admission check, policy/whitelist snapshot timing and
response/audit ownership.
Do not remove the extension contract without compatibility evidence.

### Built-in DML and published Custom DML

```mermaid
flowchart TD
    Builtin[ExecuteDmlSql: explicit grant] --> Parse[TypedDmlRuntime: verified-profile batch parse]
    Custom[CustomToolProxy: published DML and grant] --> Parse
    Parse --> Flow[TypedDmlTransactionApprovalFlow]
    Flow --> Preview[PreviewTransactionAsync under admission]
    Preview --> Approval[Bound approval provider request]
    Approval -->|Pending| Pending[PersistPendingAsync; no commit]
    Approval -->|Rejected| Reject[No commit]
    Approval -->|Approved| Fresh[Refresh policy and whitelist; acquire commit lease]
    Fresh --> Commit[CommitTransactionAsync]
    Commit --> Result[Confirmed / rejected / outcome unknown]
```

- [SqlAgentTool.Dml.cs](../backend/src/Modules/HsSqlAgent.Server/Tools/SqlAgentTool.Dml.cs)
  and CustomToolProxy both validate supported statements, resolve stable
  identities and invoke [TypedDmlTransactionApprovalFlow](../backend/src/Modules/HsSqlAgent.Server/Tools/TypedDmlTransactionApprovalFlow.cs).
- [TypedDmlRuntime](../backend/src/Modules/HsSqlAgent.Server/Services/TypedDmlRuntime.cs)
  owns preview/commit entry points; execution implementation and target evidence
  are in SqlAgent.Service/Core/Execution (including DmlCoordinator,
  DmlAtomicTransactionCoordinator, DmlTargetExecutionFence and
  DmlTargetCommitWitness). The exact provider and transaction guarantees vary.
- Both MCP surfaces use DmlAuditStatement for AST-derived audit metadata.
  The built-in envelope keeps uppercase operation names; custom tools keep
  lowercase names and approval-request correlation. Literal values are not
  included in this metadata. The response and audit envelopes remain separate.
- Approval wait is outside the preview lease; approved execution requires a
  fresh admission lease. Pending is a durable lifecycle handoff, not a commit.
  [DurableDmlApprovalLifecycle](../backend/src/Modules/HsSqlAgent.Server/Services/DurableDmlApprovalLifecycle.cs)
  is the entry point for examining pending/resume behavior.
- Lost commit/rollback confirmation is represented as outcome_unknown, not
  a proven failure. Do not automatically replay. The DML approval lifecycle
  has its own [test map](../backend/src/UnitTest/HsSqlAgent.Server.Test/Services/Dml/Approvals/README.md).

### DDL

[SqlAgentTool.Ddl.cs](../backend/src/Modules/HsSqlAgent.Server/Tools/SqlAgentTool.Ddl.cs)
requires an explicit grant and target identity, verifies provider-specific
enablement, records a request audit before mutation, acquires a lease and
dispatches to the corresponding DDL runtime. Preview is the default.
Execution approval is independent from DML approval. Host-level cancellation,
authorization denial and pre-execution failure use the returned MCP outcome
for the final audit status, error code and message. Provider-specific physical
metadata and runtime audit diagnostics remain separate.

Provider owners in Server/Services: [Postgres](../backend/src/Modules/HsSqlAgent.Server/Services/PostgresDdlRuntime.cs),
[MySQL](../backend/src/Modules/HsSqlAgent.Server/Services/MySqlDdlRuntime.cs),
[SQL Server](../backend/src/Modules/HsSqlAgent.Server/Services/SqlServerDdlRuntime.cs),
[SQLite](../backend/src/Modules/HsSqlAgent.Server/Services/SqliteDdlRuntime.cs),
[Oracle](../backend/src/Modules/HsSqlAgent.Server/Services/OracleDdlRuntime.cs),
[Firebird](../backend/src/Modules/HsSqlAgent.Server/Services/FirebirdDdlRuntime.cs).
All six runtimes and the PostgreSQL batch path share
[DdlApprovalDecisionPolicy](../backend/src/Modules/HsSqlAgent.Server/Services/DdlApprovalDecisionPolicy.cs)
for exact challenge binding, pending handling and independent approver validation.
This verdict alone is not execution authorization: expiry, current policy,
physical identity and provider-specific execution checks remain mandatory.
Do not assume equal batch, transactional or recovery semantics.
Inspect the provider implementation and its physical tests before changing it.

## 4. Compiler and runtime are distinct authorities

Start at [Facade.fs](https://github.com/tse-wei-chen/hs-sql-core/blob/v0.1.0/src/HsSqlCore.Compiler/Facade.fs)
for ParseScript, AnalyzeScript, CompileQuery, CompileDml, CompileDdl and
CompileDdlBatch entry points. Parsing and analysis are not execution approval.

For query and mutation compilation, [RewritePipeline.fs](https://github.com/tse-wei-chen/hs-sql-core/blob/v0.1.0/src/HsSqlCore.Compiler/RewritePipeline.fs)
dispatches statement intent; [RewriteQueryPipeline.fs](https://github.com/tse-wei-chen/hs-sql-core/blob/v0.1.0/src/HsSqlCore.Compiler/RewriteQueryPipeline.fs)
and [RewriteMutationPipeline.fs](https://github.com/tse-wei-chen/hs-sql-core/blob/v0.1.0/src/HsSqlCore.Compiler/RewriteMutationPipeline.fs)
expose typed bind, normalize, validate, authorize and render transitions.
The compiler file order in HsSqlCore.Compiler.fsproj is significant in F#.
Read [RELEASE-COMPATIBILITY.md](https://github.com/tse-wei-chen/hs-sql-core/blob/v0.1.0/src/HsSqlCore.Compiler/RELEASE-COMPATIBILITY.md)
before deleting a compatibility API. File prefixes alone do not prove dead code.

Separate the following questions when diagnosing a SQL rejection:
- Is the source grammar understood?
- Are the binding and semantics proven?
- Is compilation/lowering supported for the verified target?
- Does the Host grant this operation and satisfy its physical execution policy?

The View JOIN graph proof is owned by `RewriteViewJoinProof.fs`: both repeated
FROM instances and distinct-relation multi-USING graphs use one stage-local
binding, comparison, null-extension and physical-lineage algorithm. The Script
analyzer retains Catalog coordination and final projection; simple legacy JOIN
paths retain their existing contract. FROM instance identity is not a physical
Catalog relation identity.

DML cardinality and physical target proof is owned by `RewriteDmlCardinalityProof.fs`.
SQLite and SQL Server share the bounded singleton CTE traversal, not provider-specific
name or shape rules. Live key assurance stays provider-local and unchanged; pipeline
ordering, policy checks and diagnostic stages remain in `RewriteStages.fs`.

The public CLR single-statement and batch parsers share source-profile validation.
Batch splitting uses the same base lexical semantics as the core facade; script-only
lexical overrides remain separate. Public parser and AST compatibility contracts remain.

Compiler entry points share `SqlProviderCapabilityProfileRules.ValidationIssue` for
profile classification. Legacy compilers and `SqlCoreFacade` keep their distinct
exception contracts and validation order; shorter parsed-statement overloads delegate
to their own full overloads. Compatibility constructors and explicit legacy DML
compiler selection remain supported.

## 5. Existing observability and verification

[SqlCompileEvidenceObserver.cs](../backend/src/Modules/HsSqlAgent.Server/Services/SqlCompileEvidenceObserver.cs)
records verdict, decision boundary/code, source/target provider, schema and
capability-matrix versions, and evidence fingerprint through metrics,
the sql.compile.decision activity and structured logging. It is registered by
AddHsSqlAgentRuntime. Start here rather than adding a second compile logging system.
It is a compiler decision record, not a complete per-stage Host execution trace.
Do not add raw SQL, parameters, connection strings or credentials to telemetry.

[Backend test ownership](../backend/src/UnitTest/README.md) is the existing
source for test suites, CI jobs and evidence limits. Compiler/grammar proofs
belong to SqlAgent.Test; Host authorization, approvals and DDL execution
belong to HsSqlAgent.Server.Test. Use [the CI workflow](../.github/workflows/test.yml)
for the full verification matrix. Syntax corpus counts are not line coverage
or physical database execution proof.

### Admin custom-tool test execution

[CustomSqlToolController.TestExecute](../backend/src/Modules/HsSqlAgent.Server/Controllers/CustomSqlToolController.cs)
validates the definition, renders the supplied parameters and acquires SQL
admission. Query uses the configured query runtime. DML uses
TypedDmlRuntime.PreviewForInspectionAsync: verified-profile parsing, configured
compile/schema-proof dependencies and the same preview logic, under the same
lease-linked cancellation token. Its temporary challenge store is independent
of the production approval store; no approval or commit is returned to Admin.
Definition validation remains a separate conservative compiler check and does
not imply that execution is supported. A manually constructed legacy controller
without an injected DML runtime retains local defaults and its supplied observer.

## 6. Convergence backlog (review candidates, not proven defects)

| Candidate | Evidence at baseline | Acceptance condition |
| --- | --- | --- |
| Query coordination | Shared runtime/facts dispatch; entry-specific admission scopes and late-lease checks remain explicit | Review admission lifetime and policy snapshot semantics before any further convergence; preserve authorization, audit and result contracts |
| DML entry consistency | Two handlers construct the same transaction flow; shared AST audit projection with separate envelopes | Preserve distinct approval/resume metadata, current policy, durable pending behavior and unknown outcomes |
| Server composition | 16 direct project references | Separate required composition edges from genuine responsibility overlap; no assembly churn for its own sake |
| SqlCore file ownership | RewriteScriptAnalyzer.fs, RewriteStages.fs, RewriteParser.fs and RewriteRenderer.fs are about 725 KB combined | Identify cohesive responsibilities and dependency/order constraints before any move; preserve supported grammar and failure boundaries |
| Compatibility surface | Legacy/Compatibility adapters still appear in project compilation order | Establish real callers, package contract and removal policy first |
| Remaining call maps | Authentication, durable callback/resume and physical provider internals are not fully traced here | Trace each from actual entry point to decision/execution boundary before changing it |

For every subsequent convergence PR: identify the behavior owner, demonstrate
the current overlap or ambiguity, preserve security/compatibility contracts,
and run the existing relevant tests. Add tests only for a demonstrated gap.
Do not turn this map into another runtime layer or a duplicate capability registry.

## Provider / compiler boundary follow-up (R0, R4)

Boundary review baseline: `ca2aa808e28465e26244497ed735b6c91a358d3f` (develop); compiler dependency at that baseline was pinned to
`HsSqlCore.Compiler` 0.2.0 in Directory.Packages.props. This is a targeted baseline,
not an exhaustive public API or performance audit.

| Responsibility | Current / intended owner |
| --- | --- |
| Driver server-version identity and parsing | Provider.Abstractions (`ProviderServerVersion`) |
| Compiler target profile construction and execution-time exact version comparison | SqlAgent.Service (`RuntimeServerProfileVerifier`) |
| Static dialect capability rules and SQL semantic proof | HsSqlCore.Compiler |
| Native catalog metadata and transaction primitives | Concrete provider / Provider.Abstractions |
| Approval, execution orchestration and live revalidation | Agent |

The runtime version helper reads the caller's open connection; it does not open
connections, run catalog queries, grant execution authority, or assert a feature is
supported. The exact normalized identity remains separate from the parsed Version.

Known boundary debt: Provider.Abstractions references the compiler package for
legacy enum/model contracts. The independent compiler also contains existing live
SQLite and SQL Server key assurance APIs in Contracts/ClrContracts.fs (including
catalog I/O and SQL Server transaction-bound locks). Do not remove these or
replace them with caller-asserted facts: migration needs a compatible trusted
evidence boundary and real-database parity tests. Shared package extraction and
public type relocation are deferred until that compatibility/release review.


## Core 0.3.0 downstream integration

The Agent consumes the released [HsSqlCore.Compiler 0.3.0](https://www.nuget.org/packages/HsSqlCore.Compiler/0.3.0)
rather than a local project reference. The authoritative SQL capability and
behavior changes are in the upstream [release migration contract](https://github.com/tse-wei-chen/hs-sql-core/blob/v0.3.0/src/HsSqlCore.Compiler/RELEASE-COMPATIBILITY.md).
Existing downstream compiler contract cases follow the published behavior;
source grammar restrictions and host authorization remain independent.

SQLite native DML metadata explicitly reads main. TEMP shadows and TEMP
triggers targeting the requested table refuse a planning snapshot and DDL
definition observations, including in the held commit transaction. Native DDL
reads belong to SqliteProvider; Agent retains the existing schema digest
framing, fingerprint, freshness decision and approval orchestration. No new
database round trip is introduced in these reads. The legacy live assurance
factories are retained by Core; no parallel proof minting API is added.

Before deployment, drain or reissue pending previews/approvals and reconcile
unknown outcomes; don't reuse approval evidence across an unverified compiler
upgrade. Existing runtime checks, provider drivers, transaction policies,
tool defaults and approval stores remain unchanged. Core 0.3.0 captures policy
and capability collections at construction; rebuild contexts when inputs change.
