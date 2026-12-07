#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
keys=(McpKeySettings__HmacSecretKey JwtSettings__SecretKey SecretProtection__DatabasePasswords__Keys__db-1 SecretProtection__DmlPayloads__Keys__dml-1 SecretProtection__DmlFingerprintKey)

fixture() {
  mkdir "$work/$1"
  cp "$root/.env.example" "$work/$1/.env.example"
}

initialize() {
  (cd "$work/$1" && bash "$root/scripts/init-env.sh") > "$work/$1/output" 2>&1
}

fail() {
  echo "$1" >&2
  exit 1
}

# Fresh initialization: independent 32-byte keys, no logged secrets, private file.
fixture fresh
initialize fresh || fail "Fresh initialization failed"
file="$work/fresh/.env"
values=()
for key in "${keys[@]}"; do
  [[ "$(grep -c "^$key=" "$file")" == 1 ]] || fail "Missing or duplicate $key"
  value="$(sed -n "s/^$key=//p" "$file")"
  [[ "$value" =~ ^[A-Za-z0-9+/]{43}=$ ]] || fail "Invalid base64 for $key"
  [[ "$(printf '%s' "$value" | openssl base64 -d -A | wc -c | tr -d ' ')" == 32 ]] || fail "Invalid length for $key"
  for previous in "${values[@]+"${values[@]}"}"; do
    [[ "$value" != "$previous" ]] || fail "Reused secret"
  done
  values+=("$value")
  if grep -Fq -- "$value" "$work/fresh/output"; then fail "Secret printed"; fi
done
mode="$(stat -c '%a' "$file" 2>/dev/null || stat -f '%Lp' "$file")"
[[ "$mode" == 600 ]] || fail "Generated .env must have mode 600"
[[ "$(grep -c '^[A-Za-z_].*=' "$file")" == 5 ]] || fail "Unexpected environment settings"
cmp -s "$work/fresh/appsettings.json" <(sed 's|../appsettings.schema.json|deploy/appsettings.schema.json|' "$root/deploy/standalone/appsettings.Sample.json") || fail "Standalone configuration differs from template"

# Existing configuration: rerun must not alter previously issued credentials.
cp "$file" "$work/original"
if initialize fresh; then fail "Existing .env should be refused"; fi
cmp -s "$file" "$work/original" || fail "Existing .env was changed"

# Missing required template entry: fail without creating a partial .env.
fixture malformed
sed '/^JwtSettings__SecretKey=/d' "$work/malformed/.env.example" > "$work/malformed/template"
mv "$work/malformed/template" "$work/malformed/.env.example"
if initialize malformed; then fail "Malformed template should be refused"; fi
[[ ! -e "$work/malformed/.env" && ! -e "$work/malformed/appsettings.json" ]] || fail "Partial deployment was created"

# Existing symlink must never overwrite its destination.
fixture symlink
printf 'keep me\n' > "$work/target"
ln -s "$work/target" "$work/symlink/.env"
if initialize symlink; then fail "Existing symlink should be refused"; fi
[[ -L "$work/symlink/.env" && "$(cat "$work/target")" == "keep me" ]] || fail "Symlink was modified"

# Existing default Admin Store without .env: do not silently rotate keys.
fixture persisted
mkdir "$work/persisted/data"
touch "$work/persisted/data/hsqlagent.db"
if initialize persisted; then fail "Existing Admin Store should be refused"; fi
[[ ! -e "$work/persisted/.env" ]] || fail "New secrets created over persisted data"

# Distributed initialization adds one independently generated database password.
mkdir "$work/distributed"
cp "$root/.env.distributed.example" "$work/distributed/.env.distributed.example"
(cd "$work/distributed" && bash "$root/scripts/init-env.sh" --distributed) > "$work/distributed/output"
[[ "$(grep -c '^[A-Za-z_].*=' "$work/distributed/.env.distributed")" == 6 ]] || fail "Distributed secrets count"
[[ "$(grep -E '^[A-Za-z_].*=' "$work/distributed/.env.distributed" | cut -d= -f2- | sort -u | wc -l | tr -d ' ')" == 6 ]] || fail "Distributed reused secret"
cmp -s "$work/distributed/appsettings.distributed.json" <(sed 's|../appsettings.schema.json|deploy/appsettings.schema.json|' "$root/deploy/distributed/appsettings.Sample.json") || fail "Distributed configuration differs from template"
[[ "$(stat -c '%a' "$work/distributed/.env.distributed" 2>/dev/null || stat -f '%Lp' "$work/distributed/.env.distributed")" == 600 ]] || fail "Distributed secrets must be private"

fixture existing_config
printf 'keep me' > "$work/existing_config/appsettings.json"
if initialize existing_config; then fail "Existing configuration should be refused"; fi
[[ "$(cat "$work/existing_config/appsettings.json")" == 'keep me' && ! -e "$work/existing_config/.env" ]] || fail "Existing configuration changed"

fixture postgres
mkdir -p "$work/postgres/data/postgres"
if initialize postgres; then fail "Existing PostgreSQL store should be refused"; fi
[[ ! -e "$work/postgres/.env" ]] || fail "New secrets created over PostgreSQL data"

mkdir "$work/legacy"
cp "$root/.env.distributed.example" "$work/legacy/.env.distributed.example"
printf 'HMAC_KEY=existing-secret\n' > "$work/legacy/.env"
if (cd "$work/legacy" && bash "$root/scripts/init-env.sh" --distributed) >/dev/null 2>&1; then
  fail "Legacy deployment must not be reinitialized as distributed"
fi
[[ ! -e "$work/legacy/.env.distributed" && ! -e "$work/legacy/appsettings.distributed.json" ]] || fail "Created new credentials over legacy deployment"

echo "Secure initialization contracts passed."
