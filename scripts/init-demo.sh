#!/usr/bin/env bash
# Prepare a separate local demo; never modify the normal deployment.
set -euo pipefail
umask 077
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

fail() { printf '%s\n' "$1" >&2; exit 1; }

command -v sqlite3 >/dev/null || fail "SQLite CLI (sqlite3) is required."
command -v openssl >/dev/null || fail "OpenSSL is required."
[[ ! -e .demo && ! -L .demo ]] || fail "Existing .demo: refusing to overwrite. Reuse your demo configuration."
mkdir .demo
trap 'rm -rf -- .demo' EXIT
mkdir .demo/data .demo/sample
cp "$root/.env.example" .demo/.env.example
(cd .demo && bash "$root/scripts/init-env.sh" >/dev/null)

# Reuse the existing secure initializer, then keep only the five runtime secrets.
# Compose reads this private file directly; normal .env and exported variables
# do not supply demo credentials.
sed -n \
  -e 's/^HMAC_KEY=/McpKeySettings__HmacSecretKey=/p' \
  -e 's/^JWT_KEY=/JwtSettings__SecretKey=/p' \
  -e 's/^DB_ENCRYPTION_KEY=/SecretProtection__DatabasePasswords__Keys__db-1=/p' \
  -e 's/^DML_ENCRYPTION_KEY=/SecretProtection__DmlPayloads__Keys__dml-1=/p' \
  -e 's/^DML_FINGERPRINT_KEY=/SecretProtection__DmlFingerprintKey=/p' \
  .demo/.env > .demo/runtime.env
mv .demo/runtime.env .demo/.env
rm .demo/.env.example

sqlite3 -batch -bail .demo/sample/demo.db < "$root/demo/seed.sql"
trap - EXIT
printf '%s\n' 'Demo initialized in .demo. Start with: docker compose -f docker-compose.demo.yml up -d --build'
