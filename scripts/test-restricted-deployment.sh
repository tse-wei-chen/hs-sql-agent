#!/usr/bin/env bash
# Exercise the image under the single-instance Kubernetes reference constraints.
set -euo pipefail
umask 077
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
image="${1:?Pass the locally built image tag}"
work="$(mktemp -d)"
container=""
cleanup() {
  if [[ -n "$container" ]]; then docker rm -f "$container" >/dev/null 2>&1 || true; fi
  if [[ -d "$work/data" ]]; then
    docker run --rm --user 0 --entrypoint sh -v "$work:/work" "$image" \
      -c 'chown -R 0:0 /work/data && rm -rf /work/data' >/dev/null 2>&1 || true
  fi
  rm -rf -- "$work"
}
trap cleanup EXIT

# Render the real manifests (no API server or credentials required).
kubectl kustomize "$root/deploy/kubernetes" > "$work/rendered.yaml"
for kind in Deployment Service PersistentVolumeClaim; do
  grep -q "^kind: $kind$" "$work/rendered.yaml"
done

cd "$work"
cp "$root/.env.example" .
bash "$root/scripts/init-env.sh"
mkdir -m 770 data
mkdir -m 755 mounted-secrets
mkdir -m 755 mounted-secrets/..fixture
ln -s ..fixture mounted-secrets/..data
# Match Kubernetes atomic-writer layout: key names are symlinks to a
# timestamped directory. The runtime only receives mounted secret files.
# Split at the first '=' only. Bash read with IFS='=' drops a single
# trailing delimiter, corrupting the padding of a 32-byte Base64 key.
while IFS= read -r line || [[ -n "$line" ]]; do
  [[ "$line" != '#'* && "$line" == *=* ]] || continue
  key="${line%%=*}"
  value="${line#*=}"
  [[ "$value" =~ ^[A-Za-z0-9+/]{43}=$ ]] || { echo "Malformed fixture key: $key" >&2; exit 1; }
  printf '%s' "$value" > "mounted-secrets/..fixture/$key"
  chmod 440 "mounted-secrets/..fixture/$key"
  ln -s "..data/$key" "mounted-secrets/$key"
  # Verify the projected file against the original unmodified env entry.
  if ! cmp -s <(printf '%s' "${line#*=}") "mounted-secrets/$key"; then
    echo "Projected fixture changed bytes: $key" >&2
    exit 1
  fi
done < .env
# Use the container's numeric identity, regardless of runner user/group.
docker run --rm --user 0 --entrypoint sh -v "$work:/work" "$image" \
  -c 'chown 1654:1654 /work/data && chgrp 1654 /work/mounted-secrets/..fixture/*'

# Verify the exact runtime identity and mounts before trying to initialize
# the database. Keep all restrictions identical for preflight and startup.
restricted=(--user 1654:1654 --read-only --cap-drop ALL
  --security-opt no-new-privileges --tmpfs /tmp:rw,nosuid,nodev,mode=1777,size=256m
  --mount "type=bind,source=$work/appsettings.json,target=/app/appsettings.json,readonly"
  --mount "type=bind,source=$work/mounted-secrets,target=/run/secrets,readonly"
  --mount "type=bind,source=$work/data,target=/app/data")

docker run --rm "${restricted[@]}" --entrypoint sh "$image" -ec '
  test "$(id -u)" = 1654
  test -r /app/appsettings.json || { echo "Configuration mount unreadable"; exit 1; }
  for key in McpKeySettings__HmacSecretKey JwtSettings__SecretKey SecretProtection__DatabasePasswords__Keys__db-1 SecretProtection__DmlPayloads__Keys__dml-1 SecretProtection__DmlFingerprintKey; do
    test -L "/run/secrets/$key" && test -s "/run/secrets/$key" && test -r "/run/secrets/$key" || { echo "Projected secret unreadable: $key"; exit 1; }
  done
  touch /tmp/write-probe && rm /tmp/write-probe
  touch /app/data/write-probe && rm /app/data/write-probe
  exec dotnet ToolBox.dll config validate
'
[[ ! -e data/hsqlagent.db && ! -e data/data-protection-keys ]]

# All credentials are disposable, locally generated fixtures. Mask them
# before emitting diagnostics from a failing container; never dump env.
while IFS= read -r line || [[ -n "$line" ]]; do
  [[ "$line" != '#'* && "$line" == *=* ]] || continue
  value="${line#*=}"
  [[ -n "$value" ]] || continue
  if [[ "${GITHUB_ACTIONS:-}" == true ]]; then printf '::add-mask::%s\n' "$value"; fi
done < .env

show_failure() {
  docker inspect --format 'Restricted container state: exit={{.State.ExitCode}} oom={{.State.OOMKilled}}' "$container" >&2
  # Only this isolated test container is logged; fixture keys are masked.
  docker logs --tail 80 "$container" >&2
}

container="$(docker run -d "${restricted[@]}" -p 127.0.0.1::8080 "$image")"
address="$(docker port "$container" 8080/tcp)"
for attempt in {1..60}; do
  if [[ "$(docker inspect --format '{{.State.Running}}' "$container")" != true ]]; then
    echo "Restricted deployment exited before readiness." >&2
    show_failure
    exit 1
  fi
  if [[ "$(curl --silent --max-time 3 -H 'Host: localhost' --output /dev/null --write-out '%{http_code}' "http://$address/health/ready" || true)" == 200 ]]; then
    docker exec "$container" sh -c 'test "$(id -u)" = 1654 && test -s /app/data/hsqlagent.db && test -r /run/secrets/JwtSettings__SecretKey && ! touch /app/write-probe'
    [[ "$(curl --silent --max-time 3 -H 'Host: localhost' --output /dev/null --write-out '%{http_code}' "http://$address/health/live")" == 200 ]]
    docker stop --time 60 "$container" >/dev/null
    [[ "$(docker inspect --format '{{.State.ExitCode}}' "$container")" == 0 ]]
    echo "Restricted non-root, read-only filesystem and projected secret contracts passed."
    exit 0
  fi
  sleep 2
done
echo "Restricted deployment never became ready." >&2
show_failure
exit 1
