# CI workflow routing

`Tests` remains the single caller and `ci-gate` remains the stable check for triggered Tests runs. Seven local reusable workflow families run independently. Existing physical provider selectors, test coverage evidence, and artifact names remain intact.

## Daily CI (PR and push to main/develop)

| Change | Selected families | Actual Tests runner jobs (excluding Trivy and ABI baseline) |
| --- | --- | ---: |
| Root README, CONTRIBUTING, CHANGELOG or frontend README only | Native trigger skip | 0 |
| Other docs Markdown or backend test ownership README only | Route + gate | 2 |
| Frontend app or public assets | Frontend | 4 |
| Frontend dependencies/build settings | Frontend, package, deployment, security | 8 |
| SqlCore / provider / SQL service | Backend, compiler, integration, package, deployment, security | 21 |
| Admin / Auth / approval / migration modules | Backend, integration, package, deployment, security | 18 |
| Dedicated unit-test changes | Owning test families | Varies |
| Docker / Compose / Kubernetes / demo | Deployment, security | 5 |
| One reusable test workflow | Owning family + backend governance | Varies |
| Shared build configuration, caller, router, governance or unknown paths | All families | 23 |

Counts are configured runner jobs, not elapsed-time measurements; GitHub may also display skipped checks. Frontend source-only changes exercise unit tests, lint and static generation; packaging and mounted-browser checks are deferred to full release validation unless build/dependency settings also change. Common infrastructure and unclassified changes deliberately run all families.

Native `paths-ignore` deliberately lists only four exact Markdown paths. Do not expand it to a broad glob: GitHub's native changed-file list is bounded. The always-triggered Trivy workflow still independently checks the exact push/PR diff, even when Tests does not trigger. The router diffs exact event SHAs, includes deleted and renamed paths and runs all families if the comparison cannot be trusted. The exact path `backend/src/UnitTest/README.md` is documentation in this router, not a native trigger exemption; adding ownership notes to a scoped test change therefore does not broaden the selected families. Unknown sibling files (including shared build props) still select all families. Documentation-only Trivy runs still scan secrets under a separate SARIF category; code changes retain the full scan and Kubernetes policy. CodeQL stays scheduled and the benchmark stays manual. SQL Core ABI baseline remains separately path-filtered.

## Full validation before release

1. Ensure daily `Tests` on the current protected-branch push succeeded. If Tests did not trigger, the exact-head Trivy push must have succeeded and its `changes` job must have successfully executed `Confirm documentation-only push`. Missing or skipped proof cannot substitute for a successful push.
2. If that run did not execute all 23 required jobs (including native docs-only skips), dispatch **Tests** manually on that same branch and wait for every job to pass. Manual dispatch always selects all families. An already-full successful push may be reused, without a redundant run.
3. On develop, dispatch **Develop release candidate (read-only)** on develop. It verifies existing completed evidence and does not start another full test run or poll for 30 minutes. It never promotes or publishes.
4. After promotion, repeat steps 1–2 on the exact current main HEAD before publishing the Release or manually publishing NuGet.

A selective success cannot satisfy the release job inventory; a full manual run cannot mask a failed or pending push. Manual parity compares the first parent of HEAD. NuGet and Docker still enforce the exact-main full validation gate before publishing. Do not configure `ci-gate` as an unconditional required status check: a native path skip leaves it pending. Current main/develop rulesets have no required status checks. If required checks are introduced later, use an always-triggered gate design instead.

`bash scripts/test-ci-paths.sh` exercises routing using real Git commits without .NET or containers. Infrastructure.Test checks the actual called workflows and rejects skipped/incomplete release jobs.

## Integration build reuse

The repeated Server, PostgreSQL/MySQL, SQL Server, Firebird and Oracle shards build their test projects and governance CLI once per job, on the exact checked-out SHA. Subsequent filtered tests use `--no-build`, including the opt-in `physical-tests ... --no-build` gate, which still verifies each declared target framework and exact case count. Existing isolated provider service containers, selectors, timeout boundaries and sequential framework loops are unchanged. Single-pass Redis and remaining-SqlAgent jobs are unchanged. No compiled outputs are restored from another commit or shared between runners. Local governance invocations retain the default build behavior.

## Provider integration project boundary

`SqlAgent.Provider.Integration.Test` owns the six physical provider strategy suites and five native driver transport suites, including their existing fixture/harness and coverage contract. `sqlagent-test-rest` runs the remaining original project and the new project once per TFM, on the same runner sequentially. The 23-job release inventory remains unchanged. The new project has its own solution entry and does not reference the original test assembly. A physical project split alone does not guarantee faster CI; compare the combined per-framework test counts and elapsed time against the prior 482-case-per-TFM rest shard before claiming a speedup.

## Provider container startup

The remaining SQL/provider job no longer starts unused PostgreSQL 16 and MySQL 8 service containers or exports their fixed-port connection strings. The 56-case remaining shard uses offline/SQLite contracts; the independent provider project owns its physical Testcontainers fixtures. All existing fixture image versions, TLS trust boundaries, per-framework isolation and test filters remain unchanged. The native Oracle TCPS image is prefetched on the same runner during the first framework's build/offline tests. If prefetch fails, the actual fixture still acquires its image and must pass; no database proof is skipped. Compare both framework totals (482 cases each at the #778 baseline), container startup and end-to-end CI duration before claiming a speedup.

## Offline provider contracts

The 56 non-service SqlAgent.Test cases per TFM formerly executed in `sqlagent-test-rest` are now run with the same filter on the existing `sqlagent-syntax-matrix` runner, reusing the Debug assemblies produced by the preceding dual-TFM grammar matrix. The original physical job ID remains in the 23-job release contract; it now builds and runs only `SqlAgent.Provider.Integration.Test` (421 cases per TFM at #780). The Oracle image prefetch overlaps that project's dual-TFM build. No test selector, database fixture, target framework or job inventory is removed. Compare both offline and physical counts to the #780 baseline (56 + 421 per TFM) before accepting the change. Earlier sections describe the historical intermediate split; this section supersedes its placement of the offline shard.

## Network fault fixture lifetime

The existing two physical network fault methods in `NetworkFaultTestcontainersTests` now run in one exact two-case gate per framework. Both restore their own TCP route in `finally`; PostgreSQL uses independent application names and Redis uses a unique lease key. The class fixture owns one PostgreSQL, one Redis and one Toxiproxy container per test process. Running both tests in that process instead of separate invocations reduces these service container starts from twelve to six across both TFMs (excluding resource reapers), while retaining the two independent physical assertions. The combined 180-second outer timeout is the sum of the previous two 90-second limits; neither individual test's internal timeouts change. Governance rejects a missing selector or a wrong exact case count. The #783 separate gates took 12s and 23s; compare actual starts and elapsed time after this change. No test source, DB image, or release job inventory changed.
