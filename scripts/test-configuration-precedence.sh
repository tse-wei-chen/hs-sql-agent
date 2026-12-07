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
  "AdminDatabase": {"Provider":"Sqlite","ConnectionString":"Data Source=/tmp/config-smoke.db"},
  "Mcp": {"PublicEndpoint":"http://localhost:8080/mcp"},
  "RateLimiter": {"PermitLimit":"invalid-base"},
  "SqlConcurrency": {"LeaseSeconds":"invalid-base"},
  "JwtSettings": {"AccessTokenExpirationMinutes":"invalid-base"},
  "Operability": {"HealthProbeEnabled":false},
  "Telemetry": {"PrometheusEnabled":false},
  "Bootstrap": {"Enabled":false},
  "Logging": {"LogLevel":{"Default":"Warning"}}
}
JSON
cat > "$work/appsettings.Production.json" <<'JSON'
{
  "RateLimiter": {"PermitLimit":0},
  "SqlConcurrency": {"LeaseSeconds":"invalid-production"},
  "JwtSettings": {"AccessTokenExpirationMinutes":"invalid-production"}
}
JSON
chmod 644 "$work/appsettings.json" "$work/appsettings.Production.json"

{
  printf 'ASPNETCORE_ENVIRONMENT=Production\nASPNETCORE_URLS=http://+:8089\n'
  printf 'SqlConcurrency__LeaseSeconds=30\nJwtSettings__AccessTokenExpirationMinutes=invalid-environment\n'
  printf 'SecretProtection__DatabasePasswords__ActiveKeyId=db-1\n'
  printf 'SecretProtection__DatabasePasswords__Keys__db-1=%s\n' "$(openssl rand -base64 32)"
  printf 'SecretProtection__DmlPayloads__ActiveKeyId=dml-1\n'
  printf 'SecretProtection__DmlPayloads__Keys__dml-1=%s\n' "$(openssl rand -base64 32)"
  printf 'SecretProtection__DmlFingerprintKey=%s\n' "$(openssl rand -base64 32)"
  printf 'McpKeySettings__HmacSecretKey=%s\n' "$(openssl rand -hex 32)"
  printf 'JwtSettings__SecretKey=%s\n' "$(openssl rand -hex 32)"
} > "$work/secrets.env"

container="$(docker run -d --env-file "$work/secrets.env" \
  --mount "type=bind,source=$work/appsettings.json,target=/app/appsettings.json,readonly" \
  --mount "type=bind,source=$work/appsettings.Production.json,target=/app/appsettings.Production.json,readonly" \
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
    exit 0
  fi
  sleep 1
done
echo "Configuration smoke never reached the CLI-selected listener and first-run API." >&2
docker logs --tail 40 "$container" >&2
exit 1
