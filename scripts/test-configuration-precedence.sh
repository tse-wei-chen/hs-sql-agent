#!/usr/bin/env bash
# Run against the real built image. No host configuration or secrets are reused.
set -euo pipefail
umask 077

image="${1:?Pass the locally built image tag}"
work="$(mktemp -d)"
container=""
cleanup() {
  if [[ -n "$container" ]]; then docker rm -f "$container" >/dev/null 2>&1 || true; fi
  rm -rf -- "$work"
}
trap cleanup EXIT

# A different malformed value at each lower layer proves that the higher
# layer really won. The Production file must override the base file, env
# must override Production, and CLI must override both env and host URLs.
cat > "$work/appsettings.json" <<'JSON'
{
  "Connections": {"admin":{"Provider":"Sqlite","ConnectionString":"Data Source=/tmp/config-smoke.db"}},
  "AdminDatabase": {"Connection":"admin"},
  "Mcp": {"PublicEndpoint":"http://localhost:8080/mcp"},
  "Authentication": {"AllowLoopbackHttp":true},
  "RateLimiter": {"PermitLimit":"invalid-base"},
  "SqlConcurrency": {"LeaseSeconds":"invalid-base"},
  "JwtSettings": {"AccessTokenExpirationMinutes":"invalid-base"},
  "Operability": {"HealthProbeEnabled":false},
  "Telemetry": {"PrometheusEnabled":false},
  "Bootstrap": {"Enabled":true,"Databases":{
    "sales":{"Name":"Sales","Provider":"Sqlite","Database":"/tmp/sales.db","McpKeys":{"sales-reader":{"AllowedTools":["get_tables","execute_query_sql"]}}},
    "inventory":{"Name":"Inventory","Provider":"Sqlite","Database":"/tmp/inventory.db","McpKeys":{"inventory-reader":{}}}
  }},
  "Logging": {"LogLevel":{"Default":"Warning"}}
}
JSON
cat > "$work/appsettings.Production.json" <<'JSON'
{
  "RateLimiter": {"PermitLimit":0},
  "SqlConcurrency": {"LeaseSeconds":"invalid-production"},
  "JwtSettings": {"AccessTokenExpirationMinutes":"invalid-production","SecretKey":"invalid-json-secret"}
}
JSON
chmod 644 "$work/appsettings.json" "$work/appsettings.Production.json"

mkdir "$work/mounted-secrets"
printf '%s\n' "$(openssl rand -hex 32)" > "$work/mounted-secrets/JwtSettings__SecretKey"
printf '%s\n' "$(openssl rand -hex 32)" > "$work/mounted-secrets/Bootstrap__Databases__inventory__McpKeys__inventory-reader__Key"
# Environment must override the mounted file for sales; the file-only
# inventory key proves the mounted secret provider is actually consumed.
printf '%s\n' "$(openssl rand -hex 32)" > "$work/mounted-secrets/Bootstrap__Databases__sales__McpKeys__sales-reader__Key"

{
  printf 'ASPNETCORE_ENVIRONMENT=Production\nASPNETCORE_URLS=http://+:8089\n'
  printf 'SqlConcurrency__LeaseSeconds=30\nJwtSettings__AccessTokenExpirationMinutes=invalid-environment\n'
  printf 'SecretProtection__DatabasePasswords__ActiveKeyId=db-1\n'
  printf 'SecretProtection__DatabasePasswords__Keys__db-1=%s\n' "$(openssl rand -base64 32)"
  printf 'SecretProtection__DmlPayloads__ActiveKeyId=dml-1\n'
  printf 'SecretProtection__DmlPayloads__Keys__dml-1=%s\n' "$(openssl rand -base64 32)"
  printf 'SecretProtection__DmlFingerprintKey=%s\n' "$(openssl rand -base64 32)"
  printf 'McpKeySettings__HmacSecretKey=%s\n' "$(openssl rand -hex 32)"
  printf 'Bootstrap__Databases__sales__McpKeys__sales-reader__Key=%s\n' "$(openssl rand -hex 32)"
} > "$work/secrets.env"

# Share only the disposable mounted fixture secrets with the runtime GID.
sudo -n chgrp 1654 "$work/mounted-secrets" "$work/mounted-secrets/"*
chmod 750 "$work/mounted-secrets"
chmod 640 "$work/mounted-secrets/"*
container="$(docker run -d --env-file "$work/secrets.env" \
  --mount "type=bind,source=$work/appsettings.json,target=/app/appsettings.json,readonly" \
  --mount "type=bind,source=$work/appsettings.Production.json,target=/app/appsettings.Production.json,readonly" \
  --mount "type=bind,source=$work/mounted-secrets,target=/run/secrets,readonly" \
  -p 127.0.0.1::8080 "$image" \
  --urls=http://+:8080 --JwtSettings:AccessTokenExpirationMinutes=15)"
address="$(docker port "$container" 8080/tcp)"
for ((attempt=0; attempt<60; attempt++)); do
  if [[ "$(docker inspect --format '{{.State.Running}}' "$container")" != true ]]; then
    echo "Configuration smoke container exited before serving requests." >&2
    docker logs --tail 40 "$container" >&2
    exit 1
  fi
  if curl --fail --silent --max-time 2 "http://$address/api/Auth/first-run" > "$work/response" &&
      [[ "$(cat "$work/response")" == true ]]; then
    echo "Docker configuration precedence verified."
    docker stop --time 15 "$container" >/dev/null
    docker cp "$container:/tmp/config-smoke.db" "$work/admin.db"
    # A graceful SQLite shutdown normally checkpoints the WAL. If present,
    # copy it as well so inspection sees the complete committed state.
    docker cp "$container:/tmp/config-smoke.db-wal" "$work/admin.db-wal" 2>/dev/null || true
    python3 - "$work/admin.db" "$work/secrets.env" "$work/mounted-secrets" <<'PY'
import base64
import hashlib
import hmac
from pathlib import Path
import sqlite3
import sys

with open(sys.argv[2], encoding="utf-8") as file:
    environment = dict(line.rstrip("\n").split("=", 1) for line in file)
secrets = {file.name: file.read_text().rstrip("\n") for file in Path(sys.argv[3]).iterdir()}
secrets.update(environment)
with sqlite3.connect(sys.argv[1]) as db:
    rows = db.execute("""
        SELECT d.BootstrapId, k.BootstrapId, k.KeyHash, k.AllowedTools
        FROM McpAccessKeys k JOIN DbManagement d ON d.Id = k.DbManagementId
        ORDER BY d.BootstrapId
    """).fetchall()
assert len(rows) == 2, "Expected two independently provisioned named keys"
expected = {
    "inventory": ("inventory-reader", "get_schemas,get_tables,get_columns,execute_query_sql"),
    "sales": ("sales-reader", "get_tables,execute_query_sql"),
}
for database, key, stored_hash, tools in rows:
    expected_key, expected_tools = expected[database]
    assert key == expected_key and tools == expected_tools, "Resource or grant mismatch"
    raw = secrets[f"Bootstrap__Databases__{database}__McpKeys__{key}__Key"]
    digest = hmac.new(secrets["McpKeySettings__HmacSecretKey"].encode(), raw.encode(), hashlib.sha256).digest()
    assert hmac.compare_digest(stored_hash, base64.b64encode(digest).decode()), "Named secret binding mismatch"
print("Named Docker connection, mounted file secrets, environment override and read-only grants verified.")
PY
    exit 0
  fi
  sleep 1
done
echo "Configuration smoke never reached the CLI-selected listener and first-run API." >&2
docker logs --tail 40 "$container" >&2
exit 1
