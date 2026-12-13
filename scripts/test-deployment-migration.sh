#!/usr/bin/env bash
# Real persisted-store cutover using the exact CI image.
set -euo pipefail
umask 077
root="$(cd "$(dirname "$0")/.." && pwd)"
image="$1"
work="$(mktemp -d)"
phase=""
compose() {
  if [[ "$phase" == legacy ]]; then
    docker compose --project-directory "$directory" --env-file "$directory/.env" -p "$project" -f "$legacy" -f "$directory/legacy-image.yml" "$@"
  else
    docker compose -p "$project-new" -f "$directory/.migration/compose.json" "$@"
  fi
}
cleanup() {
  if [[ -n "$phase" ]]; then compose down --remove-orphans >/dev/null 2>&1 || true; fi
  docker run --rm --user 0 --entrypoint sh -v "$work:/work" "$image" -c 'rm -rf /work/standalone/data /work/distributed/data' >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT
export HSSQLAGENT_IMAGE="$image"
# Syntax failures must never be counted as expected migration refusals.
node --check "$root/scripts/migrate-deployment.mjs"
wait_ready() {
  for attempt in {1..60}; do
    if [[ "$(curl --silent --max-time 3 --output /dev/null --write-out '%{http_code}' http://127.0.0.1:8080/health/ready || true)" == 200 ]]; then return 0; fi
    sleep 2
  done
  echo "Migration fixture never reached readiness." >&2
  return 1
}
query='SELECT d."Id",d."SecretBindingId",d."BootstrapId",k."Id",k."BootstrapId",k."KeyHash",k."AllowedTools" FROM "DbManagement" d JOIN "McpAccessKeys" k ON d."Id"=k."DbManagementId";'
snapshot() {
  if [[ "$profile" == distributed ]]; then
    if [[ "$1" == before ]]; then
      compose exec -T postgres psql -U original_owner -d original_control -tAc 'UPDATE "SecurityPolicySettings" SET "QueryMaxRows"=777 WHERE "Id"=1;' >/dev/null
    fi
    compose exec -T postgres psql -U original_owner -d original_control -Atc "$query" > "$directory/$1"
    [[ "$(compose exec -T postgres psql -U original_owner -d original_control -Atc 'SELECT "QueryMaxRows" FROM "SecurityPolicySettings" WHERE "Id"=1;')" == 777 ]]
  else
    # The exact Docker image owns this isolated fixture's SQLite/WAL
    # files. Inspect with the CI runner's root privilege, without chmod,
    # chown, or changing production container identities or permissions.
    # The unprivileged shell owns the private snapshot via redirection.
    sudo -n python3 - "$directory/data/hsqlagent.db" "$query" "$1" > "$directory/$1" <<'PY'
import sqlite3, sys
with sqlite3.connect(sys.argv[1]) as db:
    if sys.argv[3] == 'before':
        db.execute('UPDATE SecurityPolicySettings SET QueryMaxRows=777 WHERE Id=1')
    assert db.execute('SELECT QueryMaxRows FROM SecurityPolicySettings WHERE Id=1').fetchone() == (777,)
    rows = db.execute(sys.argv[2]).fetchall()
    assert len(rows) == 1
    print('|'.join(map(str, rows[0])))
PY
  fi
  [[ "$(wc -l < "$directory/$1")" == 1 ]]
}
for profile in standalone distributed; do
  directory="$work/$profile"
  mkdir -p "$directory/data"
  if [[ "$profile" == distributed ]]; then
    template="$root/deploy/legacy/.env.distributed.example"
    legacy="$root/docker-compose.distributed.legacy.yml"
  else
    template="$root/deploy/legacy/.env.example"
    legacy="$root/docker-compose.legacy.yml"
  fi
  node --input-type=module - "$template" "$directory/.env" "$profile" <<'JS'
import fs from 'node:fs';
import crypto from 'node:crypto';
const [source, target, profile] = process.argv.slice(2);
const random = () => crypto.randomBytes(32).toString('base64');
const overrides = {
  HMAC_KEY: random(), JWT_KEY: random(),
  DB_ENCRYPTION_KEY_ID: 'legacy-db-key', DB_ENCRYPTION_KEY: random(),
  DML_ENCRYPTION_KEY_ID: 'legacy-dml-key', DML_ENCRYPTION_KEY: random(), DML_FINGERPRINT_KEY: random(),
  BOOTSTRAP_ENABLED: 'true', BOOTSTRAP_DB_ID: 'legacy-sales', BOOTSTRAP_DB_NAME: 'Legacy Sales',
  BOOTSTRAP_DB_PROVIDER: 'Sqlite', BOOTSTRAP_DB_DATABASE: '/app/data/sales.db',
  BOOTSTRAP_DB_HOST: '', BOOTSTRAP_DB_USERNAME: '', BOOTSTRAP_DB_PASSWORD: '',
  BOOTSTRAP_MCP_KEY_ID: 'legacy-reader', BOOTSTRAP_MCP_KEY: random(),
  BOOTSTRAP_MCP_ALLOWED_TOOLS: 'get_tables,execute_query_sql',
  SMTP_HOST: '', SMTP_USERNAME: '', SMTP_PASSWORD: '', SMTP_FROM: '',
  PASSWORD_RESET_BASE_URL: 'http://localhost:8080/reset-password', ALLOWED_HOSTS: 'localhost;127.0.0.1',
  AUDIT_RETENTION_DAYS: '0', PROMETHEUS_ENABLED: 'false',
};
if (profile === 'distributed') {
  overrides.POSTGRES_DB = 'original_control';
  overrides.POSTGRES_USER = 'original_owner';
  overrides.POSTGRES_PASSWORD = random();
  overrides.ADMIN_DATABASE_CONNECTION_STRING = 'Host=postgres;Port=5432;Database=original_control;Username=original_owner;Password=' + overrides.POSTGRES_PASSWORD + ';';
}
const values = new Map(fs.readFileSync(source, 'utf8').split('\n').filter(line => /^[A-Z_0-9]+=/.test(line)).map(line => [line.slice(0,line.indexOf('=')),line.slice(line.indexOf('=')+1)]));
for (const [key,value] of Object.entries(overrides)) values.set(key,value);
fs.writeFileSync(target, [...values].map(([key,value]) => key + '=' + value).join('\n') + '\n', {mode:0o600});
JS
  # Fail before writing output on a malformed legacy protection key.
  sed 's/^DB_ENCRYPTION_KEY=.*/DB_ENCRYPTION_KEY=invalid-fixture/' "$directory/.env" > "$directory/invalid.env"
  if node "$root/scripts/migrate-deployment.mjs" "$profile" "$directory" "$directory/invalid.env" "$image" > "$directory/refused.log" 2>&1; then
    echo "Migration accepted an invalid legacy encryption key." >&2
    exit 1
  fi
  [[ ! -e "$directory/.migration" ]]
  grep -Fxq 'Migration refused: Legacy encryption/fingerprint keys are missing, invalid or reused. Restore the original keys.' "$directory/refused.log"
  if grep -q 'invalid-fixture' "$directory/refused.log"; then
    echo "Migration diagnostic leaked fixture secret." >&2
    exit 1
  fi
  cp "$directory/.env" "$directory/source-copy"
  # Model the old root-running image with the exact current binary. No
  # root override is carried into the generated new Compose reference.
  printf 'services:\n  hs-sql-agent:\n    image: %s\n    user: "0:0"\n' "$image" > "$directory/legacy-image.yml"
  project="hsa-migration-$profile-$$"
  phase=legacy
  compose up -d --no-build hs-sql-agent >/dev/null
  wait_ready
  snapshot before
  compose down --remove-orphans >/dev/null
  phase=""
  node "$root/scripts/migrate-deployment.mjs" "$profile" "$directory" "$directory/.env" "$image"
  cmp -s "$directory/.env" "$directory/source-copy"
  [[ "$(stat -c '%a' "$directory/.migration")" == 700 ]]
  node --input-type=module - "$directory" "$profile" <<'JS'
import fs from 'node:fs';
import assert from 'node:assert/strict';
const [dir,profile] = process.argv.slice(2);
const out = dir + '/.migration';
const source = new Map(fs.readFileSync(dir+'/.env','utf8').split('\n').filter(Boolean).map(line=>[line.slice(0,line.indexOf('=')),line.slice(line.indexOf('=')+1)]));
const mapping = {HMAC_KEY:'McpKeySettings__HmacSecretKey',JWT_KEY:'JwtSettings__SecretKey',
  DB_ENCRYPTION_KEY:'SecretProtection__DatabasePasswords__Keys__legacy-db-key',
  DML_ENCRYPTION_KEY:'SecretProtection__DmlPayloads__Keys__legacy-dml-key',
  DML_FINGERPRINT_KEY:'SecretProtection__DmlFingerprintKey',
  BOOTSTRAP_MCP_KEY:'Bootstrap__Databases__legacy-sales__McpKeys__legacy-reader__Key',
  ADMIN_DATABASE_CONNECTION_STRING:'Connections__admin__ConnectionString'};
const json = fs.readFileSync(out+'/appsettings.json','utf8');
const compose = fs.readFileSync(out+'/compose.json','utf8');
for (const [old,key] of Object.entries(mapping)) {
  const filename=out+'/secrets/'+key;
  assert(fs.readFileSync(filename,'utf8') === source.get(old),'Secret bytes changed');
  assert.equal(fs.statSync(filename).mode & 0o777,0o600);
  assert(!json.includes(source.get(old)) && !compose.includes(source.get(old)), 'Secret embedded in config');
}
const config = JSON.parse(json);
assert.equal(config.AdminDatabase.Connection,'admin');
assert.deepEqual(config.Bootstrap.Databases['legacy-sales'].McpKeys['legacy-reader'].AllowedTools,['get_tables','execute_query_sql']);
assert(!config.DmlApprovalStore,'Legacy approval store was silently changed');
if(profile==='distributed'){
  assert.equal(Object.keys(config.Connections).length,2);
  assert.equal(config.CacheConfig.Connection,config.SqlConcurrency.Connection);
  assert(fs.readFileSync(out+'/postgres-password','utf8') === source.get('POSTGRES_PASSWORD'),'Postgres password changed');
  assert.equal(JSON.parse(compose).services.postgres.environment.POSTGRES_USER,'original_owner');
}
JS
  if node "$root/scripts/migrate-deployment.mjs" "$profile" "$directory" "$directory/.env" "$image" > "$directory/repeated.log" 2>&1; then
    echo "Migration overwrote existing staged output." >&2
    exit 1
  fi
  grep -Fxq 'Migration refused: Migration output already exists or cannot be created. No source files were changed.' "$directory/repeated.log"
  phase=new
  # Private staging remains unchanged until the operator explicitly grants
  # the new runtime access. A missing permission is not silently repaired.
  compose run --rm --no-deps --entrypoint sh hs-sql-agent -ec \
    'test "$(id -u):$(id -g)" = 1654:1654 && ! test -r /run/secrets/JwtSettings__SecretKey && ! test -w /app/data'
  # Only this isolated fixture's known application paths are transferred.
  # Never recurse across data/postgres or data/redis.
  sudo -n chown 1654:1654 "$directory/data"
  for name in hsqlagent.db hsqlagent.db-wal hsqlagent.db-shm sales.db audit-fallback.jsonl data-protection-keys audit-archive; do
    if sudo -n test -e "$directory/data/$name"; then
      sudo -n chown -R 1654:1654 "$directory/data/$name"
    fi
  done
  sudo -n chgrp 1654 "$directory/.migration/appsettings.json" "$directory/.migration/secrets" "$directory/.migration/secrets/"*
  chmod 640 "$directory/.migration/appsettings.json" "$directory/.migration/secrets/"*
  chmod 750 "$directory/.migration/secrets"
  compose run --rm --no-deps hs-sql-agent config validate
  compose up -d --wait --wait-timeout 180 --no-build >/dev/null
  wait_ready
  compose exec -T hs-sql-agent sh -ec 'test "$(id -u):$(id -g)" = 1654:1654 && test -r /run/secrets/JwtSettings__SecretKey && test -w /app/data'
  compose exec -T hs-sql-agent dotnet ToolBox.dll config doctor >/dev/null
  snapshot after
  cmp -s "$directory/before" "$directory/after" || { echo "Persisted resource identity or authorization changed." >&2; exit 1; }
  compose down --remove-orphans >/dev/null
  phase=""
  echo "$profile persisted-store configuration cutover passed."
done
