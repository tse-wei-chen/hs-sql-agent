#!/usr/bin/env bash
# PRs and branch pushes select affected workflow families. Manual Tests
# dispatch selects every family for exact-head release validation.
set -euo pipefail
event=${1:?event required}
base=${2:-}
head=${3:?head required}
groups=( backend sqlcore integration frontend package deployment security )
declare -A selected=()
docs_only=true
for group in "${groups[@]}"; do selected[$group]=false; done

enable() {
  local group
  for group in "$@"; do selected[$group]=true; done
}
full() {
  docs_only=false
  enable "${groups[@]}"
}
classify() {
  local path=$1
  case "$path" in
    README.md|CONTRIBUTING.md|CHANGELOG.md|frontend/README.md|backend/src/UnitTest/README.md|docs/*.md) return ;;
  esac
  docs_only=false
  case "$path" in
    frontend/app/*|frontend/public/*)
      enable frontend ;;
    frontend/*)
      enable frontend package deployment security ;;
    scripts/custom-tool-gitops.mjs|scripts/test-custom-tool-gitops.mjs)
      enable frontend ;;
    backend/src/UnitTest/SqlAgent.Test/*)
      enable backend sqlcore integration ;;
    backend/src/UnitTest/SqlAgent.Provider.Integration.Test/*)
      enable backend integration ;;
    backend/src/UnitTest/HsSqlAgent.Server.Test/*)
      enable backend integration ;;
    backend/src/UnitTest/Common.Test/*|backend/src/UnitTest/Auth.Test/*|backend/src/UnitTest/Admin.Test/*|backend/src/UnitTest/Infrastructure.Test/*|backend/src/Tools/HsSqlAgent.ApiSpec/*)
      enable backend ;;
    backend/src/Modules/HsSqlAgent.SqlCore/*|backend/src/Modules/HsSqlAgent.Provider.*/*|backend/src/Modules/SqlAgent.Service/*)
      enable backend sqlcore integration package deployment security ;;
    backend/src/Modules/Admin.Service/*|backend/src/Modules/Auth.Service/*|backend/src/Modules/HsSqlAgent.Approvals.*/*|backend/src/Modules/HsSqlAgent.PostgresMigrations/*|backend/src/Modules/HsSqlAgent.SqliteMigrations/*)
      enable backend integration package deployment security ;;
    backend/tools/HsSqlAgent.SqlCore.Benchmarks/*)
      enable sqlcore ;;
    Dockerfile|.dockerignore|docker-compose*.yml|docker-compose*.yaml|.env*.example|deploy/*|demo/*|scripts/init-env.sh|scripts/init-demo.sh|scripts/migrate-deployment.mjs|scripts/test-init-env.sh|scripts/test-demo.sh|scripts/test-mcp-playground.mjs|scripts/test-configuration-precedence.sh|scripts/test-deployment-templates.sh|scripts/test-restricted-deployment.sh|scripts/test-deployment-migration.sh|scripts/test-kubernetes-image-policy.sh)
      enable deployment security ;;
    .github/workflows/ci-backend.yml)
      enable backend ;;
    .github/workflows/ci-sqlcore.yml)
      enable backend sqlcore ;;
    .github/workflows/ci-integration.yml)
      enable backend integration ;;
    .github/workflows/ci-frontend.yml)
      enable backend frontend ;;
    .github/workflows/ci-package.yml)
      enable backend package ;;
    .github/workflows/ci-deployment.yml)
      enable backend deployment ;;
    .github/workflows/ci-security.yml)
      enable backend security ;;
    *) full ;;
  esac
}

if [[ "$event" == workflow_dispatch ]]; then
  full
elif [[ ! "$base" =~ ^[0-9a-f]{40}$ || "$base" == 0000000000000000000000000000000000000000 || ! "$head" =~ ^[0-9a-f]{40}$ ]]; then
  full
else
  paths="$(mktemp)"
  trap 'rm -f "$paths"' EXIT
  # Compare the actual PR merge candidate or push head against the exact
  # event base; no path API page/file limit and renames include both paths.
  if ! git cat-file -e "$base^{commit}" 2>/dev/null; then
    git fetch --no-tags --depth=1 origin "$base" >&2 || true
  fi
  if git diff --no-renames --name-only -z "$base" "$head" -- > "$paths"; then
    while IFS= read -r -d '' path; do classify "$path"; done < "$paths"
  else
    full
  fi
fi

printf 'docs_only=%s\n' "$docs_only"
for group in "${groups[@]}"; do printf '%s=%s\n' "$group" "${selected[$group]}"; done
