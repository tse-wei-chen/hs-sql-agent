# Kubernetes reference deployment (develop)

Single replica, SQLite Admin Store, persistent PVC, ConfigMap for ordinary settings, and mounted Secret files. No credentials are stored in these manifests. This is a single-instance reference, not an HA or rolling multi-replica contract. It requires a compatible image with the new health endpoints. Use an existing namespace and its storage class; confirm the CSI driver honors fsGroup or provision writable data owned by UID/GID 1654.

From the repository root, on a fresh installation only:

```bash
bash scripts/init-env.sh
kubectl create configmap hs-sql-agent-config --from-file=appsettings.json=appsettings.json
kubectl create secret generic hs-sql-agent-secrets --from-env-file=.env
```

Use the generated appsettings.json. Its default public MCP URL is for localhost:8080 port-forwarding. For a real service URL update AllowedHosts, Mcp.PublicEndpoint and PasswordReset.BaseUrl before creating the ConfigMap. Configure trusted TLS termination and network access separately. Do not publish an uninitialized admin console to the internet. If using a private registry, configure image pull credentials separately.

Edit the image placeholder in deployment.yaml to a compatible versioned tag (prefer an immutable SHA-256 digest) from the project's published `ghcr.io/tse-wei-chen/hs-sql-agent` repository, then:

```bash
kubectl apply -k deploy/kubernetes
kubectl rollout status deployment/hs-sql-agent
kubectl port-forward service/hs-sql-agent 8080:8080
```

Open http://localhost:8080 and finish the first-run setup. The mounted secret file names are canonical .NET configuration keys, not positional resource indices. The Pod runs as the .NET runtime non-root UID, with a read-only root filesystem, dedicated writable /tmp and persistent /app/data. Kubernetes Secrets are not encrypted merely by base64 encoding: configure cluster encryption, RBAC and restricted access. Protect backups of the PVC and original secret material together.

## Lifecycle and upgrades

- Startup and liveness use /health/live. Readiness uses /health/ready, independent of the UI/login state. Readiness requires the initialized Admin Store security policy row and connectivity to every configured Redis dependency; target databases are not probed.
- Configuration and secrets are startup-bound. After changing either, restart the Deployment; a subPath ConfigMap mount is not live-reloaded. Never regenerate protection/signing keys over an existing store. Preserve old encryption keys while rotating, and preserve Data Protection keys, audit fallback/archive and database files on the PVC.
- Keep replicas=1 and Recreate. The application may hold stateful MCP sessions and startup performs migrations. Do not start another writer, scale replicas, mount the same SQLite PVC into another running instance, or switch to rolling upgrades without a separately verified migration and session-routing design.
- ASP.NET Core has a 45-second shutdown budget; Kubernetes allows 60 seconds. Readiness is false once stopping begins. This is bounded graceful termination, not a guarantee of draining every in-memory metric, MCP session or DML operation. Before maintenance, stop new work and resolve outstanding approvals/unknown outcomes. Never blindly replay a possibly committed mutation.
- Do not delete the PVC to upgrade or rollback. Inspect the release's database compatibility and take tested backups; restore consistent configuration, data and keys together if needed. Image rollback alone may be unsafe after migrations.

The reference is structurally rendered by CI and its security/mount/health contract is exercised using the actual image under Docker; cluster-specific storage, ingress and networking are operator responsibilities.

The repository's Trivy scan explicitly trusts its release registry, GHCR, using the native KSV-0125 data configuration. A separate blocking CI check restricts the rendered reference to the exact first-party image repository, and verifies that an unrelated registry and an unrelated GHCR publisher are rejected. This is a source-template policy, not cluster admission control or cryptographic image-signature verification. Operators should enforce their own registry, digest and provenance policies on deployed workloads.
