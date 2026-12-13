# CI workflow routing

`Tests` remains the single caller and `ci-gate` remains the stable daily check. Seven local reusable workflow families run independently. Existing physical provider selectors, test coverage evidence, and artifact names remain intact.

## Daily CI (PR and push to main/develop)

| Change | Selected families | Actual Tests runner jobs (excluding Trivy and ABI baseline) |
| --- | --- | ---: |
| Root README, CONTRIBUTING, CHANGELOG, frontend README or docs Markdown only | Route + gate | 2 |
| Frontend app or public assets | Frontend | 4 |
| Frontend dependencies/build settings | Frontend, package, deployment, security | 8 |
| SqlCore / provider / SQL service | Backend, compiler, integration, package, deployment, security | 22 |
| Admin / Auth / approval / migration modules | Backend, integration, package, deployment, security | 19 |
| Dedicated unit-test changes | Owning test families | Varies |
| Docker / Compose / Kubernetes / demo | Deployment, security | 5 |
| One reusable test workflow | Owning family + backend governance | Varies |
| Shared build configuration, caller, router, governance or unknown paths | All families | 24 |

Counts are configured runner jobs, not elapsed-time measurements; GitHub may also display skipped checks. Frontend source-only changes exercise unit tests, lint and static generation; packaging and mounted-browser checks are deferred to full release validation unless build/dependency settings also change. Common infrastructure and unclassified changes deliberately run all families.

The router diffs exact event SHAs, includes deleted and renamed paths and runs all families if the comparison cannot be trusted. Documentation-only Trivy runs still scan secrets under a separate SARIF category; code changes retain the full scan and Kubernetes policy. CodeQL stays scheduled and the benchmark stays manual. SQL Core ABI baseline remains separately path-filtered.

## Full validation before release

1. Ensure daily `Tests` on the current protected-branch push succeeded.
2. If that run did not execute all 24 required jobs, dispatch **Tests** manually on that same branch and wait for every job to pass. Manual dispatch always selects all families. An already-full successful push may be reused, without a redundant run.
3. On develop, dispatch **Develop release candidate (read-only)** on develop. It verifies existing completed evidence and does not start another full test run or poll for 30 minutes. It never promotes or publishes.
4. After promotion, repeat steps 1–2 on the exact current main HEAD before publishing the Release or manually publishing NuGet.

A selective success cannot satisfy the release job inventory; a full manual run cannot mask a failed or pending push. Manual parity compares the first parent of HEAD. NuGet and Docker still enforce the exact-main full validation gate before publishing. Set the required status check to `ci-gate` if desired; do not require conditional family jobs.

`bash scripts/test-ci-paths.sh` exercises routing using real Git commits without .NET or containers. Infrastructure.Test checks the actual called workflows and rejects skipped/incomplete release jobs.

## Integration build reuse

The repeated Server, PostgreSQL/MySQL, SQL Server, Firebird and Oracle shards build their test projects and governance CLI once per job, on the exact checked-out SHA. Subsequent filtered tests use `--no-build`, including the opt-in `physical-tests ... --no-build` gate, which still verifies each declared target framework and exact case count. Existing isolated provider service containers, selectors, timeout boundaries and sequential framework loops are unchanged. Single-pass Redis is unchanged. The remaining-SqlAgent shard is separately split by target framework, with one test invocation per isolated runner. No compiled outputs are restored from another commit or shared between runners. Local governance invocations retain the default build behavior.

## Remaining SQL strategy/provider tests

The `sqlagent-test-rest` job is a two-entry framework matrix (net10.0, net8.0), with independent runner-local database services and Testcontainers fixtures. The original filter is identical on both entries, and both results are mandatory in exact-head release evidence. The previous run recorded 482 successful, zero skipped cases per framework; compare counts and job durations after this change. One additional runner can reduce the serial critical path but increases independent container startup and queue pressure. Other provider shards retain their existing isolated/sequential behavior.
