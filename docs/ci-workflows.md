# CI workflow routing

`Tests` remains the single caller and `ci-gate` remains the stable daily check. Seven local reusable workflow families run independently; existing physical provider selectors, test coverage evidence, and artifact names remain intact.

| Change | Pull request | Push to main/develop |
| --- | --- | --- |
| Root README, CONTRIBUTING, frontend README or docs Markdown only | Route + gate | Route + gate |
| Frontend application | Frontend + dependency security | Full |
| Frontend package/build config | Frontend + package + deployment + dependency security | Full |
| SqlCore / provider / SQL service | Backend + compiler + integration + package + deployment + dependency security | Full |
| Dedicated unit-test changes | Owning test families | Full |
| Docker / Compose / Kubernetes / demo | Deployment + dependency security | Full |
| Shared build configuration, scripts, CI or unknown paths | Full | Full |

The router diffs exact event SHAs, includes deleted and renamed paths and runs all families if the comparison cannot be trusted. Documentation-only Trivy runs still scan secrets under a separate SARIF category (so they cannot overwrite the full scan); code changes retain the full scan and Kubernetes policy. CodeQL stays scheduled and the benchmark stays manual.

The develop release candidate is skipped for documentation-only pushes. For publication at a documentation-only HEAD, run **Tests** manually on the current protected branch, then (on develop) run **Develop release candidate (read-only)** manually. Publication still requires the exact main HEAD, successful push evidence and all named full-validation jobs; a successful manual run cannot mask a failed or pending push. Manual parity compares the first parent of HEAD. A failed code push must be corrected or rerun, not bypassed by dispatch.

A Release event no longer duplicates Tests: NuGet and Docker retain the prior successful exact-main evidence gate before publication. Set the required status check to `ci-gate` if desired; do not require individual conditional jobs.

`bash scripts/test-ci-paths.sh` runs the routing regression cases without .NET or containers. Infrastructure.Test checks the actual called workflows and rejects skipped/incomplete release jobs.
