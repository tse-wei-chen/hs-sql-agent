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
active=(docker compose -p "$project" -f docker-compose.yml)
"${active[@]}" config --quiet
"${active[@]}" up -d --wait --wait-timeout 180 --no-build
[[ "$(curl --fail --silent --max-time 5 http://127.0.0.1:8080/api/Auth/first-run)" == true ]]
[[ -s data/hsqlagent.db ]]
"${active[@]}" down --remove-orphans
active=()
# Separate fresh directories; never reuse real deployment data.
mkdir distributed
cd distributed
cp "$root/.env.distributed.example" "$root/docker-compose.distributed.yml" .
bash "$root/scripts/init-env.sh" --distributed
active=(docker compose --env-file .env.distributed -p "$project" -f docker-compose.distributed.yml)
"${active[@]}" config --quiet
"${active[@]}" up -d --wait --wait-timeout 180 --no-build
[[ "$(curl --fail --silent --max-time 5 http://127.0.0.1:8080/api/Auth/first-run)" == true ]]
# Verify the actual Admin Store was migrated on Postgres, not a fallback SQLite file.
[[ ! -e data/hsqlagent.db ]]
[[ "$("${active[@]}" exec -T postgres psql -U hsqlagent -d hsqlagent -tAc 'SELECT count(*) FROM "__AdminMigrationsHistory";')" =~ ^[1-9][0-9]*$ ]]
[[ "$("${active[@]}" exec -T redis redis-cli ping)" == PONG ]]
[[ -z "$("${active[@]}" port postgres 5432 2>/dev/null || true)" ]]
[[ -z "$("${active[@]}" port redis 6379 2>/dev/null || true)" ]]
"${active[@]}" restart hs-sql-agent
for attempt in {1..45}; do
  if [[ "$(curl --fail --silent --max-time 2 http://127.0.0.1:8080/api/Auth/first-run || true)" == true ]]; then
    echo "Standalone and distributed Compose deployment contracts passed."
    exit 0
  fi
  sleep 2
done
echo "Distributed service did not recover after restart." >&2
exit 1
