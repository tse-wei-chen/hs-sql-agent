#!/usr/bin/env bash
# Fresh installs only. Never regenerate secrets for a persisted control plane.
set -euo pipefail
umask 077
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
fail() { printf '%s\n' "$1" >&2; exit 1; }

profile=standalone
env_file=.env
settings=appsettings.json
keys=(McpKeySettings__HmacSecretKey JwtSettings__SecretKey SecretProtection__DatabasePasswords__Keys__db-1 SecretProtection__DmlPayloads__Keys__dml-1 SecretProtection__DmlFingerprintKey)
case "${1:-}" in
  "") ;;
  --distributed)
    profile=distributed
    env_file=.env.distributed
    settings=appsettings.distributed.json
    keys+=(Connections__admin__Password)
    ;;
  --demo) profile=demo ;;
  *) fail "Usage: bash scripts/init-env.sh [--distributed]" ;;
esac
[[ $# -le 1 ]] || fail "Too many arguments."
[[ ! -e "$env_file" && ! -L "$env_file" ]] || fail "Existing $env_file: refusing to overwrite. Keep your current keys."
[[ ! -e "$settings" && ! -L "$settings" ]] || fail "Existing $settings: refusing to overwrite."
# Do not accidentally initialize another profile over a legacy or existing
# installation; both regular profiles share the data root.
if [[ "$profile" == distributed ]]; then
  [[ ! -e .env && ! -L .env && ! -e appsettings.json && ! -L appsettings.json ]] ||
    fail "Existing standalone or legacy configuration: migrate explicitly."
elif [[ "$profile" == standalone ]]; then
  [[ ! -e .env.distributed && ! -L .env.distributed && ! -e appsettings.distributed.json && ! -L appsettings.distributed.json ]] ||
    fail "Existing distributed configuration: migrate explicitly."
fi
# Both normal profiles share the data root; an existing store must be migrated.
# The isolated demo invokes this initializer from its own working directory.
[[ ! -e data/hsqlagent.db && ! -L data/hsqlagent.db &&
   ! -e data/postgres && ! -L data/postgres ]] || fail "Existing Admin Store: restore your original secrets instead of generating new keys."
template="$env_file.example"
[[ -f "$template" && -r "$template" ]] || fail "Missing $template. Run from the deployment directory."
command -v openssl >/dev/null || fail "OpenSSL is required to generate secure random keys."

for key in "${keys[@]}"; do
  [[ "$(grep -c "^$key=" "$template")" == 1 ]] || fail "Template must contain exactly one $key entry."
done

tmp="$(mktemp "$env_file.tmp.XXXXXX")"
config_tmp=""
published=false
cleanup() {
  if [[ "$published" != true && -n "$config_tmp" && ! -L "$settings" && "$settings" -ef "$config_tmp" ]]; then
    rm -f -- "$settings"
  fi
  rm -f -- "$tmp"
  [[ -z "$config_tmp" ]] || rm -f -- "$config_tmp"
}
trap cleanup EXIT
config_tmp="$(mktemp "$settings.tmp.XXXXXX")"
# The copied file lives at the deployment root (or one level below for demo).
schema_path=deploy/appsettings.schema.json
[[ "$profile" != demo ]] || schema_path=../deploy/appsettings.schema.json
sed "s|../appsettings.schema.json|$schema_path|" "$root/deploy/$profile/appsettings.Sample.json" > "$config_tmp"
chmod 644 "$config_tmp"

while IFS= read -r line || [[ -n "$line" ]]; do
  key="${line%%=*}"
  if [[ "$line" == *=* && " ${keys[*]} " == *" $key "* ]]; then
    secret="$(openssl rand -base64 32)"
    [[ "$secret" =~ ^[A-Za-z0-9+/]{43}=$ ]] || fail "Secret generation failed."
    printf '%s=%s\n' "$key" "$secret"
  elif [[ "$line" =~ ^[[:space:]]*(#.*)?$ ]]; then
    printf '%s\n' "$line"
  else
    fail "Unexpected non-secret template entry."
  fi
done < "$template" > "$tmp"

# Publish without replacing existing files; verify the destination identity.
ln -n "$config_tmp" "$settings" || fail "Could not create $settings without overwriting."
[[ ! -L "$settings" && "$settings" -ef "$config_tmp" ]] || fail "Configuration destination changed."
ln -n "$tmp" "$env_file" || fail "Could not create $env_file without overwriting."
[[ ! -L "$env_file" && "$env_file" -ef "$tmp" ]] || fail "Secret destination changed."
published=true
printf '%s\n' "Created $settings and private $env_file. Back up and reuse the same secrets."
