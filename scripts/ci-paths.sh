#!/usr/bin/env bash
# PRs select affected workflow families; protected-branch code pushes and
# manual validation retain the full release-evidence contract.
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
    README.md|CONTRIBUTING.md|frontend/README.md|docs/*.md) return ;;
  esac
  docs_only=false
  case "$path" in
    frontend/package.json|frontend/pnpm-lock.yaml|frontend/pnpm-workspace.yaml|frontend/nuxt.config.ts)
      enable frontend package deployment security ;;
    frontend/*)
      enable frontend security ;;
    backend/src/UnitTest/SqlAgent.Test/*)
      enable backend sqlcore integration ;;
    backend/src/UnitTest/HsSqlAgent.Server.Test/*)
      enable backend integration ;;
    backend/src/UnitTest/Common.Test/*|backend/src/UnitTest/Auth.Test/*|backend/src/UnitTest/Admin.Test/*)
      enable backend ;;
    backend/src/Modules/HsSqlAgent.SqlCore/*|backend/src/Modules/HsSqlAgent.Provider.*/*|backend/src/Modules/SqlAgent.Service/*)
      enable backend sqlcore integration package deployment security ;;
    Dockerfile|.dockerignore|docker-compose*.yml|docker-compose*.yaml|.env*.example|deploy/*|demo/*)
      enable deployment security ;;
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
    if [[ "$event" != pull_request && "$docs_only" == false ]]; then full; fi
  else
    full
  fi
fi

printf 'docs_only=%s\n' "$docs_only"
for group in "${groups[@]}"; do printf '%s=%s\n' "$group" "${selected[$group]}"; done
