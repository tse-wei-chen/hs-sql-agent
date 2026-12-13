#!/usr/bin/env bash
# Exercise the checked-in Compose templates with the exact CI image.
set -euo pipefail
umask 077
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export HSSQLAGENT_IMAGE="${1:?Pass the locally built image tag}"
work="$(mktemp -d)"
project="hsa-deploy-smoke-$$"
active=()
cleanup() {
  if ((${#active[@]})); then "${active[@]}" down --volumes --remove-orphans >/dev/null 2>&1 || true; fi
  # PostgreSQL's bind-mounted directory is private and owned by its
  # container UID. Remove only this test's isolated data using the CI image.
  if [[ -d "$work/data" || -d "$work/distributed/data" ]]; then
    docker run --rm --user 0 --entrypoint sh -v "$work:/work" "$HSSQLAGENT_IMAGE" \
      -c 'rm -rf /work/distributed/data /work/data' >/dev/null 2>&1 || true
  fi
  rm -rf -- "$work"
}
trap cleanup EXIT
cd "$work"
cp "$root/.env.example" "$root/docker-compose.yml" .
# Legacy secrets must not silently select default configuration or start a new store.
printf 'HMAC_KEY=legacy-fixture\nJWT_KEY=legacy-fixture\n' > .env
if docker compose -p "$project" config --quiet >/dev/null 2>&1; then
  echo "Legacy env was accepted by the new Compose contract." >&2
  exit 1
fi
rm .env

bash "$root/scripts/init-env.sh"
# Explicit fresh bind-mount preparation; never let Docker create a root-owned
# application directory on behalf of the unprivileged runtime.
sudo -n install -d -m 0700 -o 1654 -g 1654 data
active=(docker compose -p "$project" -f docker-compose.yml)
"${active[@]}" config --quiet
# Run the exact container CLI before startup. It must not create the Admin
# Store or data protection key directory, even when the path is configured.
"${active[@]}" run --rm --no-deps hs-sql-agent config validate > "$work/validate.log" 2>&1
grep -q '^PASS Configuration:' "$work/validate.log"
sudo -n test ! -e data/hsqlagent.db
sudo -n test ! -e data/data-protection-keys
if "${active[@]}" run --rm --no-deps -e JwtSettings__SecretKey=fixture-invalid-secret hs-sql-agent config validate > "$work/invalid.log" 2>&1; then
  echo "Validation accepted a missing/short signing key." >&2
  exit 1
fi
grep -q '^FAIL JwtSettings:SecretKey:' "$work/invalid.log"
! grep -q 'fixture-invalid-secret' "$work/invalid.log"
if "${active[@]}" run --rm --no-deps -e DmlApproval__Provider=Webhook hs-sql-agent config validate > "$work/webhook.log" 2>&1; then
  echo "Validation accepted incomplete webhook configuration." >&2
  exit 1
fi
grep -q '^FAIL DmlApproval:Webhook:' "$work/webhook.log"
if "${active[@]}" run --rm --no-deps hs-sql-agent config doctor > "$work/uninitialized.log" 2>&1; then
  echo "Doctor incorrectly reported an absent SQLite store healthy." >&2
  exit 1
fi
grep -q '^FAIL AdminDatabase:' "$work/uninitialized.log"
sudo -n test ! -e data/hsqlagent.db
sudo -n test ! -e data/data-protection-keys
"${active[@]}" up -d --wait --wait-timeout 180 --no-build
[[ "$(curl --fail --silent --max-time 5 http://127.0.0.1:8080/api/Auth/first-run)" == true ]]
"${active[@]}" exec -T hs-sql-agent sh -ec 'test "$(id -u):$(id -g)" = 1654:1654 && test -w /app/data && ! test -w /app/ToolBox.dll'
sudo -n test -s data/hsqlagent.db
[[ "$(curl --silent --output /dev/null --write-out '%{http_code}' http://127.0.0.1:8080/health/live)" == 200 ]]
[[ "$(curl --silent --output /dev/null --write-out '%{http_code}' http://127.0.0.1:8080/health/ready)" == 200 ]]
"${active[@]}" exec -T hs-sql-agent dotnet ToolBox.dll config doctor > "$work/sqlite-doctor.log"
grep -q '^PASS AdminDatabase:' "$work/sqlite-doctor.log"
# SIGTERM must produce a normal host exit, not a timeout/SIGKILL.
standalone_id="$("${active[@]}" ps -q hs-sql-agent)"
"${active[@]}" stop hs-sql-agent
[[ "$(docker inspect --format '{{.State.ExitCode}}' "$standalone_id")" == 0 ]]
sudo -n test -s data/hsqlagent.db
"${active[@]}" down --remove-orphans
active=()
# Separate fresh directories; never reuse real deployment data.
mkdir distributed
cd distributed
cp "$root/.env.distributed.example" "$root/docker-compose.distributed.yml" .
bash "$root/scripts/init-env.sh" --distributed
sudo -n install -d -m 0700 -o 1654 -g 1654 data
active=(docker compose --env-file .env.distributed -p "$project" -f docker-compose.distributed.yml)
"${active[@]}" config --quiet
"${active[@]}" up -d --wait --wait-timeout 180 --no-build
[[ "$(curl --fail --silent --max-time 5 http://127.0.0.1:8080/api/Auth/first-run)" == true ]]
# Verify the actual Admin Store was migrated on Postgres, not a fallback SQLite file.
sudo -n test ! -e data/hsqlagent.db
"${active[@]}" exec -T hs-sql-agent sh -ec 'test "$(id -u):$(id -g)" = 1654:1654 && test -w /app/data'
[[ "$("${active[@]}" exec -T postgres psql -U hsqlagent -d hsqlagent -tAc 'SELECT count(*) FROM "__AdminMigrationsHistory";')" =~ ^[1-9][0-9]*$ ]]
[[ "$("${active[@]}" exec -T redis redis-cli ping)" == PONG ]]
"${active[@]}" exec -T hs-sql-agent dotnet ToolBox.dll config doctor > "$work/distributed-doctor.log"
grep -q '^PASS AdminDatabase:' "$work/distributed-doctor.log"
grep -q '^PASS Redis (CacheConfig, RateLimiter, SecurityPolicySync, OutboundDeliverySync, SqlConcurrency, DmlApprovalStore):' "$work/distributed-doctor.log"
# Exercise a real failed authentication without printing the supplied password.
if "${active[@]}" exec -T -e Connections__admin__Password=fixture-wrong-password hs-sql-agent dotnet ToolBox.dll config doctor > "$work/failed-doctor.log" 2>&1; then
  echo "Doctor accepted invalid PostgreSQL credentials." >&2
  exit 1
fi
grep -q '^FAIL AdminDatabase:' "$work/failed-doctor.log"
! grep -q 'fixture-wrong-password' "$work/failed-doctor.log"
for service in postgres redis; do
  bindings="$(docker inspect --format '{{json .HostConfig.PortBindings}}' "$("${active[@]}" ps -q "$service")")"
  [[ "$bindings" == '{}' || "$bindings" == null ]]
done
wait_for_status() {
  local path="$1" expected="$2"
  for attempt in {1..45}; do
    if [[ "$(curl --silent --max-time 3 --output /dev/null --write-out '%{http_code}' "http://127.0.0.1:8080$path" || true)" == "$expected" ]]; then
      return 0
    fi
    sleep 2
  done
  echo "Expected HTTP $expected at $path." >&2
  return 1
}

# A real dependency outage must remove readiness without restarting the host.
app_id="$("${active[@]}" ps -q hs-sql-agent)"
"${active[@]}" stop redis
wait_for_status /health/ready 503
wait_for_status /health/live 200
[[ "$(docker inspect --format '{{.State.Running}}' "$app_id")" == true ]]
"${active[@]}" start redis
wait_for_status /health/ready 200
# Independently prove Admin Store loss is also reflected in readiness.
"${active[@]}" stop postgres
wait_for_status /health/ready 503
wait_for_status /health/live 200
"${active[@]}" start postgres
wait_for_status /health/ready 200
[[ "$("${active[@]}" ps -q hs-sql-agent)" == "$app_id" ]]
[[ "$(docker inspect --format '{{.RestartCount}}' "$app_id")" == 0 ]]

"${active[@]}" restart hs-sql-agent
wait_for_status /health/ready 200
[[ "$(curl --fail --silent --max-time 5 http://127.0.0.1:8080/api/Auth/first-run)" == true ]]
echo "Standalone and distributed Compose lifecycle contracts passed."
