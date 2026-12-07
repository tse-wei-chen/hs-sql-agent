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
while IFS='=' read -r key value; do
  [[ "$key" != '#'* && -n "$key" ]] || continue
  printf '%s' "$value" > "mounted-secrets/..fixture/$key"
  chmod 440 "mounted-secrets/..fixture/$key"
  ln -s "..data/$key" "mounted-secrets/$key"
done < .env
# Use the container's numeric identity, regardless of runner user/group.
docker run --rm --user 0 --entrypoint sh -v "$work:/work" "$image" \
  -c 'chown 1654:1654 /work/data && chgrp 1654 /work/mounted-secrets/..fixture/*'

container="$(docker run -d --user 1654:1654 --read-only --cap-drop ALL \
  --security-opt no-new-privileges --tmpfs /tmp:rw,nosuid,nodev,size=256m \
  --mount "type=bind,source=$work/appsettings.json,target=/app/appsettings.json,readonly" \
  --mount "type=bind,source=$work/mounted-secrets,target=/run/secrets,readonly" \
  --mount "type=bind,source=$work/data,target=/app/data" \
  -p 127.0.0.1::8080 "$image")"
address="$(docker port "$container" 8080/tcp)"
for attempt in {1..60}; do
  if [[ "$(docker inspect --format '{{.State.Running}}' "$container")" != true ]]; then
    echo "Restricted deployment exited before readiness." >&2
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
exit 1
