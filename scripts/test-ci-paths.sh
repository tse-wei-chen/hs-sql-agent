#!/usr/bin/env bash
set -euo pipefail
script="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/ci-paths.sh"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
cd "$tmp"
git init -q
git config user.name "CI routing test"
git config user.email "ci@example.invalid"
git commit --allow-empty -qm base
base="$(git rev-parse HEAD)"
commit_path() {
  mkdir -p "$(dirname "$1")"
  printf 'change\n' > "$1"
  git add -- "$1"
  git commit -qm "$1"
}
assert_route() {
  local actual=$1 docs=$2 enabled=$3 group expected
  grep -Fxq "docs_only=$docs" <<< "$actual"
  for group in backend sqlcore integration frontend package deployment security; do
    expected=false
    if [[ " $enabled " == *" $group "* ]]; then expected=true; fi
    grep -Fxq "$group=$expected" <<< "$actual" || {
      printf 'Unexpected route for %s:\n%s\n' "$group" "$actual" >&2
      exit 1
    }
  done
}
all="backend sqlcore integration frontend package deployment security"
# Pure documentation is cheap on PR and protected-branch push.
commit_path README.md
doc_head="$(git rev-parse HEAD)"
assert_route "$(bash "$script" pull_request "$base" "$doc_head")" true ""
assert_route "$(bash "$script" push "$base" "$doc_head")" true ""
# Test ownership documentation must not broaden scoped test changes to full CI.
git switch --detach -q "$base"
commit_path backend/src/UnitTest/README.md
test_doc_head="$(git rev-parse HEAD)"
for event in pull_request push; do
  assert_route "$(bash "$script" "$event" "$base" "$test_doc_head")" true ""
done
commit_path backend/src/UnitTest/HsSqlAgent.Server.Test/Services/Ddl/ExampleTests.cs
server_test_head="$(git rev-parse HEAD)"
for event in pull_request push; do
  assert_route "$(bash "$script" "$event" "$base" "$server_test_head")" false "backend integration"
done
# Unknown siblings must still force full validation.
commit_path backend/src/UnitTest/Directory.Build.props
assert_route "$(bash "$script" pull_request "$server_test_head" "$(git rev-parse HEAD)")" false "$all"
# Rename from executable test code to the README must still select the source owner.
git switch --detach -q "$server_test_head"
git rm -q backend/src/UnitTest/README.md
git mv backend/src/UnitTest/HsSqlAgent.Server.Test/Services/Ddl/ExampleTests.cs backend/src/UnitTest/README.md
git commit -qm test-code-to-doc
assert_route "$(bash "$script" pull_request "$server_test_head" "$(git rev-parse HEAD)")" false "backend integration"
assert_route "$(bash "$script" workflow_dispatch "" "$test_doc_head")" false "$all"
git switch --detach -q "$doc_head"
# Mixed documentation/frontend changes do not hide the code change.
commit_path frontend/app/page.vue
front_head="$(git rev-parse HEAD)"
assert_route "$(bash "$script" pull_request "$base" "$front_head")" false "frontend"
assert_route "$(bash "$script" push "$base" "$front_head")" false "frontend"
# Renames out of a code path cannot be misclassified as documentation.
mkdir -p docs
git mv frontend/app/page.vue docs/page.md
git commit -qm rename
assert_route "$(bash "$script" pull_request "$front_head" "$(git rev-parse HEAD)")" false "frontend"
# Shared build/unknown paths and an unavailable base fail open to all tests.
before="$(git rev-parse HEAD)"
commit_path backend/Directory.Build.props
assert_route "$(bash "$script" pull_request "$before" "$(git rev-parse HEAD)")" false "$all"
assert_route "$(bash "$script" pull_request invalid "$doc_head")" false "$all"
# Changed dependencies / deployment / scoped workflow / auth transitive host.
for entry in \
  'frontend/pnpm-lock.yaml:frontend package deployment security' \
  'Dockerfile:deployment security' \
  '.github/workflows/ci-integration.yml:backend integration' \
  'backend/src/Modules/Auth.Service/Service.cs:backend integration package deployment security' \
  'backend/src/UnitTest/SqlAgent.Provider.Integration.Test/Strategies/OracleStrategyTests.cs:backend integration' \
  'backend/Directory.Packages.props:backend sqlcore integration frontend package deployment security' \
  'backend/src/Modules/HsSqlAgent.Provider.Abstractions/HsSqlAgent.Provider.Abstractions.csproj:backend sqlcore integration package deployment security' \
  'backend/src/Common/Common.cs:backend sqlcore integration frontend package deployment security' \
  'CHANGELOG.md:'; do
  before="$(git rev-parse HEAD)"
  commit_path "${entry%%:*}"
  expected="${entry#*:}"
  docs=false
  if [[ -z "$expected" ]]; then docs=true; fi
  for event in pull_request push; do
    assert_route "$(bash "$script" "$event" "$before" "$(git rev-parse HEAD)")" "$docs" "$expected"
  done
done
# Manual validation of an otherwise skipped documentation head is full.
assert_route "$(bash "$script" workflow_dispatch "" "$doc_head")" false "$all"
echo "CI path routing contracts passed"
