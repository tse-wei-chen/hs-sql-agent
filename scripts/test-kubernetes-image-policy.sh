#!/usr/bin/env bash
# Positive/negative controls for the native Trivy registry policy and the
# narrower first-party publisher boundary. No images are pulled or executed.
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"
work="$(mktemp -d)"
trap 'rm -rf -- "$work"' EXIT

kubectl kustomize deploy/kubernetes > "$work/reference.yaml"

# Inspect parsed YAML, including init and ephemeral containers, rather than
# trusting a substring or a matching registry hostname alone.
check_repository() {
  ruby -ryaml -e '
    expected = %r{\Aghcr\.io/tse-wei-chen/hs-sql-agent(?::[A-Za-z0-9_][A-Za-z0-9_.-]*|@sha256:[a-f0-9]{64})\z}
    workloads = YAML.load_stream(File.read(ARGV.fetch(0))).compact.select { |doc| doc["kind"] == "Deployment" }
    abort "Expected exactly one reference Deployment" unless workloads.size == 1
    spec = workloads.first.fetch("spec").fetch("template").fetch("spec")
    containers = spec.fetch("containers") + spec.fetch("initContainers", []) + spec.fetch("ephemeralContainers", [])
    abort "Unexpected container image repository" if containers.empty? || containers.any? { |c| !expected.match?(c.fetch("image")) }
  ' "$1"
}
check_repository "$work/reference.yaml"
sed 's|ghcr.io/tse-wei-chen/hs-sql-agent|ghcr.io/untrusted-publisher/hs-sql-agent|g' "$work/reference.yaml" > "$work/wrong-publisher.yaml"
if check_repository "$work/wrong-publisher.yaml" >/dev/null 2>&1; then
  echo "First-party image policy accepted a different GHCR publisher." >&2
  exit 1
fi

# Run the actual scanner using the same configuration as the SARIF workflow.
# Include passing checks so absence of a warning is not mistaken for proof
# that the registry check was evaluated.
trivy --config .github/trivy.yaml config --include-non-failures --format json \
  --output "$work/trusted.json" "$work/reference.yaml"
jq -e 'any(.Results[]?.Misconfigurations[]?; ((.ID // .AVDID // "") | test("KSV-?0*125$")) and .Status == "PASS")' "$work/trusted.json" >/dev/null

sed 's|ghcr.io/tse-wei-chen/hs-sql-agent|untrusted.example.invalid/hs-sql-agent|g' "$work/reference.yaml" > "$work/untrusted.yaml"
trivy --config .github/trivy.yaml config --include-non-failures --format json \
  --output "$work/untrusted.json" "$work/untrusted.yaml"
jq -e 'any(.Results[]?.Misconfigurations[]?; ((.ID // .AVDID // "") | test("KSV-?0*125$")) and .Status == "FAIL")' "$work/untrusted.json" >/dev/null

# Also enforce the actual repository-wide SARIF result, not just the fixtures.
jq -e 'all(.runs[]?.results[]?; ((.ruleId // "") | test("KSV-?0*125$")) | not)' trivy-results.sarif >/dev/null
echo "Trusted registry and exact first-party image policy verified."
