#!/usr/bin/env bash
# Initialize a fresh standalone Docker installation from the repository root.
set -euo pipefail
umask 077

fail() {
  printf '%s\n' "$1" >&2
  exit 1
}

[[ ! -e .env && ! -L .env ]] || fail "Existing .env: refusing to overwrite. Keep your current keys."
[[ ! -e data/hsqlagent.db && ! -L data/hsqlagent.db ]] || fail "Existing Admin Store: restore your original .env instead of generating new keys."
[[ -f .env.example && -r .env.example ]] || fail "Run from the directory containing .env.example."
command -v openssl >/dev/null || fail "OpenSSL is required to generate secure random keys."

for key in HMAC_KEY JWT_KEY DB_ENCRYPTION_KEY DML_ENCRYPTION_KEY DML_FINGERPRINT_KEY; do
  [[ "$(grep -c "^$key=" .env.example)" == 1 ]] || fail "Template must contain exactly one $key entry."
done

tmp="$(mktemp .env.tmp.XXXXXX)"
trap 'rm -f -- "$tmp"' EXIT
chmod 600 "$tmp"

while IFS= read -r line || [[ -n "$line" ]]; do
  case "$line" in
    HMAC_KEY=*|JWT_KEY=*|DB_ENCRYPTION_KEY=*|DML_ENCRYPTION_KEY=*|DML_FINGERPRINT_KEY=*)
      key="${line%%=*}"
      secret="$(openssl rand -base64 32)"
      [[ "$secret" =~ ^[A-Za-z0-9+/]{43}=$ ]] || fail "Secret generation failed."
      printf '%s=%s\n' "$key" "$secret"
      ;;
    *) printf '%s\n' "$line" ;;
  esac
done < .env.example > "$tmp"

# A hard link publishes the complete private file without replacing another
# initializer's file. Do not follow an existing destination symlink.
ln -n "$tmp" .env || fail "Could not create .env without overwriting."
[[ ! -L .env && .env -ef "$tmp" ]] || fail "Destination changed during initialization."
printf '%s\n' "Created private .env. Keep a secure backup; reuse these keys across restarts."
