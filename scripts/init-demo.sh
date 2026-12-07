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
(cd .demo && bash "$root/scripts/init-env.sh" --demo >/dev/null)
rm .demo/.env.example

sqlite3 -batch -bail .demo/sample/demo.db < "$root/demo/seed.sql"
trap - EXIT
printf '%s\n' 'Demo initialized in .demo. Start with: docker compose -f docker-compose.demo.yml up -d --build'
