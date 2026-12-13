#!/usr/bin/env bash
set -euo pipefail
umask 077
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"

fail() { echo "$1" >&2; exit 1; }

if [[ "${1:-}" == --smoke ]]; then
  cd "$root"
  bash scripts/init-demo.sh
  sudo -n chown 1654:1654 .demo/data
  sudo -n chgrp 1654 .demo/sample .demo/sample/demo.db
  chmod 750 .demo/sample
  chmod 640 .demo/sample/demo.db
  compose=(docker compose -f docker-compose.demo.yml)
  trap '"${compose[@]}" down --remove-orphans' EXIT
  "${compose[@]}" up -d --build
  ready=false
  for attempt in {1..60}; do
    if curl --fail --silent --max-time 3 http://127.0.0.1:8081/ >/dev/null; then
      ready=true
      break
    fi
    sleep 2
  done
  [[ "$ready" == true ]] || fail "Demo host did not start"
  [[ "$(sudo -n sqlite3 -readonly .demo/data/hsqlagent.db "SELECT count(*) FROM DbManagement WHERE BootstrapId='demo-sales' AND SqlProvider='Sqlite' AND Database='/app/demo/demo.db';")" == 1 ]] || fail "Demo database was not registered"
  [[ "$(sudo -n sqlite3 -readonly .demo/data/hsqlagent.db 'SELECT count(*) FROM McpAccessKeys;')" == 0 ]] || fail "Demo must not automatically provision a key"
  "${compose[@]}" exec -T hs-sql-agent sh -c 'test "$(id -u):$(id -g)" = 1654:1654 && test -r /app/demo/demo.db && ! touch /app/demo/write-probe' || fail "Sample mount is not read-only"
  echo "Demo Host startup, registration and read-only sample mount passed."
  node --experimental-strip-types scripts/test-mcp-playground.mjs
  exit 0
fi

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
mkdir -p "$work/data"
printf 'EXISTING_SETTING=keep\n' > "$work/.env"
printf 'existing admin store\n' > "$work/data/hsqlagent.db"
# Initialize without a real database, preserving the normal deployment.
(cd "$work" && bash "$root/scripts/init-demo.sh") > "$work/output" 2>&1 || fail "Fresh demo initialization failed"
[[ "$(cat "$work/.env")" == 'EXISTING_SETTING=keep' && "$(cat "$work/data/hsqlagent.db")" == 'existing admin store' ]] || fail "Normal deployment changed"
[[ -f "$work/.demo/sample/demo.db" && ! -e "$work/.demo/data/hsqlagent.db" ]] || fail "Sample and control plane not separated"
[[ "$(sqlite3 -readonly "$work/.demo/sample/demo.db" 'PRAGMA integrity_check;')" == ok ]] || fail "Sample database corrupt"
[[ "$(sqlite3 -readonly "$work/.demo/sample/demo.db" 'SELECT count(*) FROM orders JOIN customers ON orders.customer_id=customers.id;')" == 4 ]] || fail "Expected four joined sample orders"
[[ "$(stat -c '%a' "$work/.demo/.env")" == 600 ]] || fail "Demo secret file not private"

# Existing demo must preserve both the sample and secrets.
cp "$work/.demo/.env" "$work/secret-before"
cp "$work/.demo/sample/demo.db" "$work/db-before"
if (cd "$work" && bash "$root/scripts/init-demo.sh") >/dev/null 2>&1; then fail "Existing demo should be refused"; fi
cmp -s "$work/secret-before" "$work/.demo/.env" || fail "Demo secrets changed"
cmp -s "$work/db-before" "$work/.demo/sample/demo.db" || fail "Demo sample changed"

# Check the actual Compose configuration, not a second handwritten model.
docker compose --project-directory "$work" -f "$root/docker-compose.demo.yml" config --format json > "$work/config.json"
node --input-type=module - "$work/config.json" "$work" <<'JS'
import fs from 'node:fs';
import assert from 'node:assert/strict';
const config = JSON.parse(fs.readFileSync(process.argv[2], 'utf8'));
const work = process.argv[3];
const service = config.services['hs-sql-agent'];
assert.equal(config.name, 'hs-sql-agent-demo');
assert.equal(service.container_name, undefined);
assert.equal(service.ports.length, 1);
assert.equal(service.ports[0].host_ip, '127.0.0.1');
assert.equal(String(service.ports[0].published), '8081');
assert.equal(service.ports[0].target, 8080);
assert.equal(service.volumes.length, 3);
assert(service.volumes.some(v => v.source === work + '/.demo/sample' && v.target === '/app/demo' && v.read_only === true));
assert(service.volumes.some(v => v.source === work + '/.demo/data' && v.target === '/app/data' && !v.read_only));
assert(service.volumes.some(v => v.source === work + '/.demo/appsettings.json' && v.target === '/app/appsettings.json' && v.read_only === true));
const settings = JSON.parse(fs.readFileSync(work + '/.demo/appsettings.json', 'utf8'));
assert.equal(settings.$schema, '../deploy/appsettings.schema.json');
assert.equal(settings.Connections.admin.ConnectionString, 'Data Source=/app/data/hsqlagent.db');
assert.equal(settings.AdminDatabase.Connection, 'admin');
assert.equal(settings.Bootstrap.Databases['demo-sales'].Provider, 'Sqlite');
assert.equal(settings.Bootstrap.Databases['demo-sales'].Database, '/app/demo/demo.db');
assert.equal(settings.Mcp.PublicEndpoint, 'http://localhost:8081/mcp');
const e = service.environment;
assert.equal(Object.keys(e).length, 5);
assert(!Object.keys(e).some(k => k.includes('__McpKeys__')));
const secrets = ['McpKeySettings__HmacSecretKey','JwtSettings__SecretKey','SecretProtection__DatabasePasswords__Keys__db-1','SecretProtection__DmlPayloads__Keys__dml-1','SecretProtection__DmlFingerprintKey'].map(k => e[k]);
assert.equal(new Set(secrets).size, 5);
for (const value of secrets) {
  assert.match(value, /^[A-Za-z0-9+/]{43}=$/);
  assert.equal(Buffer.from(value, 'base64').length, 32);
  assert(!fs.readFileSync(work + '/output','utf8').includes(value));
}
JS
echo "Demo initialization, preservation and Compose isolation contracts passed."
