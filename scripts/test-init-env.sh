#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
keys=(HMAC_KEY JWT_KEY DB_ENCRYPTION_KEY DML_ENCRYPTION_KEY DML_FINGERPRINT_KEY)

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
diff -u <(grep -Ev '^(HMAC_KEY|JWT_KEY|DB_ENCRYPTION_KEY|DML_ENCRYPTION_KEY|DML_FINGERPRINT_KEY)=' "$work/fresh/.env.example") \
        <(grep -Ev '^(HMAC_KEY|JWT_KEY|DB_ENCRYPTION_KEY|DML_ENCRYPTION_KEY|DML_FINGERPRINT_KEY)=' "$file") >/dev/null || fail "Unrelated configuration changed"

# Existing configuration: rerun must not alter previously issued credentials.
cp "$file" "$work/original"
if initialize fresh; then fail "Existing .env should be refused"; fi
cmp -s "$file" "$work/original" || fail "Existing .env was changed"

# Missing required template entry: fail without creating a partial .env.
fixture malformed
sed '/^JWT_KEY=/d' "$work/malformed/.env.example" > "$work/malformed/template"
mv "$work/malformed/template" "$work/malformed/.env.example"
if initialize malformed; then fail "Malformed template should be refused"; fi
[[ ! -e "$work/malformed/.env" ]] || fail "Partial .env was created"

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

echo "Secure initialization contracts passed (5 scenarios)."
