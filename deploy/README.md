# Deployment templates (develop)

These templates require an image built from compatible source; they do not target older published images. Application settings belong in JSON, infrastructure in Compose, and secrets in the private env file or a protected configuration provider.

## Fresh standalone

```bash
bash scripts/init-env.sh
sudo install -d -m 0700 -o 1654 -g 1654 data
docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build
```

The initializer copies the standalone sample into `appsettings.json` and generates exactly five independent random secrets in `.env` (mode 600). Edit JSON before starting if needed. To use a compatible versioned release image instead of compiling source, set `HSSQLAGENT_IMAGE=ghcr.io/tse-wei-chen/hs-sql-agent:<compatible-tag>` and run `docker compose up -d`. The local image tag is `hs-sql-agent:local`. Do not use the build overlay for a release image.

## Fresh distributed installation

```bash
bash scripts/init-env.sh --distributed
sudo install -d -m 0700 -o 1654 -g 1654 data
docker compose --env-file .env.distributed -f docker-compose.distributed.yml -f docker-compose.build.yml up -d --build
```

For a compatible published image, set `HSSQLAGENT_IMAGE` and omit the build overlay. This creates `appsettings.distributed.json` and `.env.distributed` with six secrets: the five protection/signing keys and one PostgreSQL password shared by the database container and the named Admin Store connection. PostgreSQL and Redis have health checks, persistent storage, and no published host ports. All six distributed capabilities explicitly reference the single Redis primary. This is a single-host reference deployment, not a highly available cluster or quorum-fenced Redis. Redis is isolated on the project network, with no password by default; for external or shared networks configure authentication and TLS separately. Both normal profiles share the host port and data root: do not run them simultaneously. Do not use a fresh initialization to migrate an existing Admin Store.

The application listener is loopback-only by default (8080); the demo uses 8081. For external access, configure the public URL, AllowedHosts, trusted reverse proxy/TLS and port mapping deliberately before exposing first-run signup. Use a least-privileged target database identity. Health checks use the dedicated readiness endpoint, not first-run login state. See the lifecycle contract below.

## Demo

```bash
bash scripts/init-demo.sh
sudo chown 1654:1654 .demo/data
sudo chgrp 1654 .demo/sample .demo/sample/demo.db
chmod 750 .demo/sample
chmod 640 .demo/sample/demo.db
docker compose -f docker-compose.demo.yml up -d --build
```

Isolated private `.demo/.env`, `.demo/appsettings.json`, read-only sample DB and independent Admin Store. No automatic MCP key is issued.

## Browser authentication and TLS

The built-in Admin UI uses a mount-scoped HttpOnly, Secure, SameSite=Strict rotating refresh cookie, restricted to `/api/auth/browser`, and a short-lived Bearer Access Token held only in JavaScript memory. App initialization and eligible API 401s exchange the cookie at `POST /api/auth/browser/refresh`; ordinary APIs never accept the cookie. Only safe reads are automatically retried once. Refresh credential rejection is HTTP 401 with `code: refresh_token_invalid`; permission/CSRF failures are 403 and transient errors do not mean logout. Existing browser logins require a fresh sign-in after this cookie protocol upgrade; legacy browser storage and the obsolete API-wide v1 cookie are cleared for the active mount. Upgrade all replicas together; deleting a browser cookie does not revoke credentials on an older server instance. The public Bearer API remains compatible by default; see the optional upgrade cutoff below.

Browser sessions have a server-enforced idle timeout (`Authentication:BrowserSessionIdleMinutes`, default 30, range 1–1440) and a fixed absolute lifetime (`Authentication:BrowserSessionAbsoluteHours`, default 12, range 1–24). Remember Me persists the Secure cookie and uses `Authentication:BrowserRememberMeDays` (default 30, range 1–30), but does not bypass idle expiry. Both absolute lifetimes remain capped by `JwtSettings:RefreshTokenExpirationDays`. Valid authenticated browser access requests and refresh exchanges advance durable activity; neither extends the absolute lifetime. Same-origin tabs serialize refresh and explicit credential changes using Web Locks where available. Strict server-side reuse detection revokes the session if an old rotated credential is replayed; browsers without Web Locks may require reauthentication after concurrent rotation. Background authenticated polling counts as request activity, so this is not a human-presence detector. Expired cookies require a new sign-in. An observed idle-expired session is durably revoked; relaxing the idle setting does not revive a session already revoked. Bearer token refresh remains compatible unless the optional cutoff applies.

The Admin Store is authoritative for browser session validity and last activity. Every accepted browser API authentication checks and touches the durable row, while the existing runtime-state cache uses the configured Memory (IMemoryCache) or Redis provider. Redis does not replace the Admin Store or remove the per-request activity write. The packed SQLite/Chromium operating-budget test checks this write count and absence of dashboard polling; it is not a distributed performance guarantee.

For existing JWT deployments, [Bearer session cutover](../docs/bearer-session-cutover.md) explains the optional `JwtSettings:BearerSessionNotBeforeUtc` configuration, coordinated upgrade, and the risk of removing it before older credentials have expired or been revoked. Browser storage cleanup alone is not server-side token revocation. Preserve host-owned authentication and scoped machine keys.

Packaged Admin HTML uses an enforced Content Security Policy with approved inline script hashes, same-origin scripts, no framing, no referrer, nosniff and no-store. Inline styles remain permitted for the current UI; this is defense in depth, not a guarantee against all XSS.

The generated loopback-only Compose profiles explicitly set `Authentication:AllowLoopbackHttp=true` for local access using `http://localhost:8080` (demo port 8081). The opt-in applies to Admin REST (including Bearer and Management keys), the mounted host session, OIDC callback and MCP transport, regardless of built-in or host identity. The cookie is still marked Secure; a browser must support Secure cookies on loopback HTTP. This is a local development/trial exception, not encrypted transport. Keep the host port bound to loopback, restrict AllowedHosts, and do not expose this profile through a network listener, tunnel or proxy. A Host check alone does not enforce network isolation.

For network-exposed deployments set `Authentication:AllowLoopbackHttp=false` (the default), use HTTPS, and configure trusted forwarding so ASP.NET Core sees the correct external scheme and host. HsSqlAgent checks ASP.NET Core's resolved request scheme, not raw Forwarded or X-Forwarded-Proto values. Configure trusted proxy forwarding before HsSqlAgent middleware; the application does not configure proxy trust for you. Direct HTTP on these protected surfaces returns 403 without redirect. The caller must use HTTPS from the first request; rejecting HTTP cannot undo a credential already sent over plaintext. Webhook callbacks and outbound provider TLS are separate controls. Persist and protect the Data Protection keys and Admin Store across restarts, and share the appropriate keys and identity state between authorized replicas. Existing local configuration files are not overwritten by initialization; explicitly enable the local exception only for genuinely loopback-only installations.

## Authentication key ring and upgrade

When `EnterpriseIdentity:DataProtectionKeyPath` is configured, built-in cookies, OIDC state/nonce and MFA share one isolated provider. Keep the path on durable storage and the application name stable across replicas of the same deployment. Use a different ring and application name for each independent deployment. If no path is configured, the legacy host provider remains in use.

For production, provision an RSA private-key PFX on a restricted read-only secret mount, separate from the writable ring. Configure for example:

```json
"EnterpriseIdentity": {
  "DataProtectionKeyPath": "/app/data/data-protection-keys",
  "DataProtectionApplicationName": "HsSqlAgent",
  "DataProtectionCertificate": { "Path": "/run/secrets/dp.pfx" },
  "DataProtectionPreviousCertificates": [],
  "AllowLegacyMfaProtection": true
}
```

Supply `EnterpriseIdentity__DataProtectionCertificate__Password` through protected configuration. Mount the PFX at the configured path in every authorized replica; the standard Compose file does not provision this certificate. To rotate the wrapping certificate, deploy the replacement as the current certificate and keep the old private-key PFX in `DataProtectionPreviousCertificates` (each entry has `Path` and a separately supplied `Password`). Native Data Protection encrypts newly generated keys with the active certificate; it does not re-encrypt existing XML or immediately regenerate every key. Back up and restore the entire ring and retained certificates, keep previous certificates until all dependent keys/payloads have safely retired, and verify restart/decryption before removing them. Existing plaintext XML must be treated as sensitive and reviewed for a controlled key/data migration. A configured certificate is not proof that all historical keys are encrypted.

During a coordinated upgrade preserve the original Host Data Protection ring and discriminator as well as the new isolated ring. Legacy MFA ciphertext is upgraded only after a valid TOTP (or during successful enrollment confirmation); new ciphertext is versioned and cannot fall back to the old ring. Recovery codes alone do not migrate it. Disable `AllowLegacyMfaProtection` only after all legacy secrets are migrated or safely re-enrolled. If the host ring is lost, use the existing controlled account recovery and MFA re-enrollment process; do not bypass MFA. In-flight OIDC login may need to restart. Do not run older binaries against migrated MFA data; prepare verified backup/recovery before rollout. Runtime Doctor is a configuration check, not an at-rest or recovery attestation.

## Production lifecycle

| Endpoint | Contract |
| --- | --- |
| GET /health/live | 200 while the HTTP process can serve requests, independent of dependencies. |
| GET /health/ready | 200 after a successful initialized Admin Store and selected Redis check; 503 before success, after failure/staleness, or while stopping. |

Both are standalone ToolBox endpoints, anonymous and empty-bodied, with no credentials or dependency details. Embedded hosts retain their own lifecycle and health endpoints. Readiness checks run every 10 seconds, in parallel for distinct connections, and expire after 25 seconds; no connection is opened for an individual HTTP probe. Redis connectivity is required for readiness even for a consumer configured to permit degraded operation. A readiness response is not an authorization, full schema audit, SQL-target or DML consistency proof. The SQL runtime's existing fail-closed boundaries are unchanged.

Compose uses readiness for its health check and grants a 60-second stop grace period for the standalone process's 45-second ASP.NET Core shutdown timeout. Termination stops readiness and permits bounded normal request shutdown; it does not guarantee all outstanding MCP sessions, background telemetry or mutations complete. Quiesce work, drain approvals and reconcile uncertain outcomes before planned maintenance.

See the [single-instance Kubernetes reference](kubernetes/README.md) for ConfigMap, mounted Secrets, non-root read-only runtime, PVC and native startup/liveness/readiness probes. This is not a multi-replica/HA guarantee.

## Validate configuration and diagnose dependencies

The generated JSON includes a local JSON Schema reference for editor completion and type checking. Keep `deploy/appsettings.schema.json` beside the repository's deployment templates (or adjust the relative `$schema` path when copying the file elsewhere). The schema describes canonical JSON and legacy shapes; it intentionally does not require secret values in JSON, resolve configuration overlays, verify references or replace runtime validation.

After building/pulling a compatible image and initializing the configuration:

```bash
docker compose run --rm --no-deps hs-sql-agent config validate
docker compose exec hs-sql-agent dotnet ToolBox.dll config doctor
```

For distributed mode use the same `--env-file .env.distributed -f docker-compose.distributed.yml` flags as startup. Outside containers, run `dotnet ToolBox.dll config validate` or `dotnet ToolBox.dll config doctor` with the same configuration providers as startup. Both accept ordinary ASP.NET Core configuration arguments after the subcommand.

`validate` reuses standard Hosting registration and native connection-string parsing; it does not build or start the HTTP host, create the Admin Store, provision resources or contact network dependencies. It checks selected configuration and the webhook options without making an approval request. `doctor` additionally opens the configured Admin Store and executes SELECT 1 (SQLite read-only mode, no automatic file creation), and PINGs each distinct selected Redis connection. A fresh uninitialized SQLite file fails doctor until initialized. Results contain code-owned setting areas and no raw connection strings, credentials or exception dumps. Exit code 0 means the selected checks passed, 1 means a check failed, 2 means incorrect command usage.

These are intentionally bounded checks, not proof of successful schema migration, bootstrap identity/secret availability in an existing store, OIDC discovery, SMTP delivery, target database SQL, public endpoint routing or full production readiness. Use normal host startup and real health/operability checks for those contracts.

## Secrets and ordinary settings

Set JWT, HMAC and protection keys only in the secret file; optional secrets use canonical .NET configuration keys (for example `Connections__admin__Password`, `EnterpriseIdentity__ClientSecret`, `PasswordReset__SmtpPassword`, or named Bootstrap key/password paths). For a feature not enabled in JSON, do not add its secret. Mounting files at `/run/secrets` is supported by the image; for a file-only deployment use your own Compose environment/secret declarations instead of the example's required env-file bindings. Use protected secret storage in production. Never commit env files, mounted secrets or local appsettings. The sample requires canonical secret names and rejects an old short-name env file. Do not export conflicting environment variables. For optional secrets containing Compose interpolation characters, use Compose quoting rules or mounted files. Back up the data, signing keys and encryption keys securely. Preserve existing key IDs and key-ring entries.

### Signing and protection key rotation

Use independent randomly generated values for built-in JWT, MCP HMAC, database-password encryption, DML-payload encryption and DML fingerprinting. Active and retained protection material must never be reused as signing material, including its Base64 representation. Runtime registration rejects these conflicts; Runtime Doctor reports them without disclosing values. Host-owned authentication remains the host's responsibility.

- **JWT:** coordinate replacement of the signing secret on every replica; there is no old-signing-key acceptance window. Existing Bearer access, refresh and MFA challenge tokens stop validating. Cookie tickets use a separate ring; JWT rotation alone does not revoke browser sessions. Explicitly revoke affected sessions for incident recovery and require new sign-in.
- **MCP HMAC:** stored MCP key hashes are not reversible. Changing this secret invalidates keys derived from the old secret; there is no dual-HMAC transition. Quiesce and drain the deployment, inventory and explicitly revoke/reissue affected MCP keys (including any bootstrap-managed keys through their supported management path), update clients, and clear stale validation cache state before resuming. Do not assume database restore or a rolling mixed-secret deployment preserves access. Management API keys have their own independent hash/lifecycle and are not rotated by this setting.
- **Protection rings:** keep the original key IDs and retained material while any ciphertext references them. Back up the Admin Store together with both key rings and the fingerprint key; restore in an isolated environment and verify decryption and outstanding DML lifecycle state before serving traffic. Changing the fingerprint key can invalidate outstanding approval evidence; drain/reconcile before a coordinated change. Do not automatically retry unknown DML outcomes. Retiring an encryption key requires verified migration of all dependent data, not merely changing the active key ID.

These are coordinated operational procedures, not online secret rewrap or automatic disaster recovery.

### Non-root runtime and existing data

The image now defaults to numeric UID/GID 1654:1654, consistent with the Kubernetes reference. The application payload remains root-owned; the image provides a private writable `/app/data`, but a bind mount replaces its ownership. The fresh Linux Docker examples explicitly prepare the host directory; do not run those fresh-install commands against existing data. Rootless Docker, user-namespace remapping, Docker Desktop and remote/shared filesystems may map numeric ownership differently: provision equivalent access in the effective container identity and verify it before startup.

For existing installations stop and drain the old host, reconcile DML outcomes, back up data and all original secrets/rings, and inventory the configured SQLite files (including WAL/SHM), audit paths, application-owned Data Protection directories and any custom writable paths. Transfer ownership or grant narrowly scoped read/write/traverse access to the new effective runtime identity for **only those application-owned paths**, including the parent application data directory. Preserve original keys, permissions on other resources and data contents. Do not recursively chown the entire distributed data tree: PostgreSQL and Redis retain their independent identities and subdirectories. Review legacy Host Data Protection key storage as well (including the old root user's ring); explicitly preserve/mount the original ring with the same discriminator and access for legacy MFA recovery before migration. The new home directory does not automatically carry old root-home keys. Do not reset or regenerate keys.

Keep ordinary config readable and mounted secrets private. For a staged legacy migration on a standard Linux Docker host, after reviewing the still-private staged files, grant only the application group access to the mounted app config and secret files:

```bash
sudo chgrp 1654 .migration/appsettings.json .migration/secrets .migration/secrets/*
chmod 640 .migration/appsettings.json .migration/secrets/*
chmod 750 .migration/secrets
```

Keep the enclosing .migration directory private (700), and leave the separately mounted PostgreSQL password file and PostgreSQL/Redis data directories unchanged. For other mounted secrets or certificates grant only the new runtime identity the required read access. Do not make secrets world-readable. Inspect symlinks, ownership and ACLs before changing any real deployment. These are explicit operator steps, not automatic migration or permission repair.

Before exposing traffic, run the selected Compose profile's one-off container with `--entrypoint sh` and `id; test -r /app/appsettings.json && test -w /app/data` (also check each configured secret mount and existing application file), then `config validate`, start, verify readiness and `config doctor`. An unreadable mount is an upgrade blocker; do not work around it with root execution or a fresh store. Test restart, credential use and restore in your environment. The shipped bind mounts refuse implicit creation of the application data directory.

### Bounded MCP credential delegation

Existing Management API keys with global MCP create/edit permissions can no longer issue, update, clone or rotate MCP credentials. Reissue a database-scoped Management key with an explicit delegation ceiling through the Management Keys screen or API (`mcpDelegation: { tools, tables, permitLimit, windowSeconds }`). Only the four read-only built-ins are supported; select tools explicitly, use nonempty literal table names, set child expiry in UTC no later than parent expiry, and use Custom rate mode with the same fixed window and a permit count no greater than the ceiling. Updates and immediate rotation check persisted source and proposed target; machine clone, database rebind and grace rotation are denied. Human/host operations retain their existing authorization. Rate limits are per child key, not an aggregate provisioning quota. Revoking the parent prevents future delegated operations, but does not automatically revoke already issued children. Explicitly revoke children as part of incident response. Database-wide schema names may be visible if get_schemas is explicitly granted.

### MCP key lifecycle upgrade

Upgrade every MCP authentication replica together before resuming traffic. New admissions read the authoritative Admin Store, including the bound database configuration, rather than trusting a positive validation cache. Old replicas can still accept stale snapshots and are not supported in a mixed-version rollout. Keep the Admin Store available and monitor admission latency and database load. This does not cancel SQL already admitted before a change.

A rotated predecessor retains only its original, shortened grace expiry; it cannot be rotated again or edited. Revoke it explicitly or let it expire. Existing historical grace predecessors have no reliable rotation marker in the old schema: inventory and revoke/reissue them before resuming traffic. The new nullable marker does not invent historical rotation evidence.

## Existing deployments

The previous Compose mappings are preserved in `docker-compose.legacy.yml` and `docker-compose.distributed.legacy.yml`; legacy examples are in `deploy/legacy/`. These are temporary migration references, not recommended for fresh installs. Keep the original checkout and image tag available for rollback; pin the existing compatible image explicitly for distributed legacy deployment. Standalone legacy Compose retains its original source-build behavior. Do not combine legacy and new services in one Compose project.

Before migrating, stop the old deployment, drain outstanding DML approvals where applicable, back up the Admin Store and all original secrets, and inventory the effective settings. Move ordinary settings into the matching JSON template and copy the **original** secrets into canonical configuration paths (e.g. HMAC_KEY → McpKeySettings__HmacSecretKey). Preserve all previous key IDs, passwords, HMAC hashes and BootstrapId values; don't recreate the database. For distributed installations preserve the original database name/user/password and data volume; the fresh defaults are not a migration recipe. In particular, the postgres image does not change its existing user or password just because its environment changes. Remove stale indexed and inline connection overrides. Do not switch approval-store implementations while any approval is outstanding. Do not expose the service until its settings and connection checks have been verified. The migration utility below stages the shipped legacy mapping; custom deployments and actual release/schema upgrades still require review.

See [Hosting configuration](../backend/src/Modules/HsSqlAgent.Hosting/README.md) for named resources, references and key-per-file precedence.

### Stage the shipped legacy Compose configuration

Requires Node.js 22 and Docker Compose. From the new checkout, specify the original deployment directory, original env file and a compatible image (use the exact built image for unreleased develop):

```bash
node scripts/migrate-deployment.mjs standalone /path/to/old-deployment /path/to/old-deployment/.env hs-sql-agent:local
```

Use `distributed` and the original env-file path for distributed mode. Docker Compose resolves the archived legacy mappings with the supplied env file and current shell environment; run with the same interpolation overrides as the old deployment, and compare privately with the actual deployed settings. The tool refuses Compose warnings rather than guessing at missing settings. It does not inspect arbitrary custom Compose files, live container overrides, extra key-ring entries, external secret providers or database contents.

The utility creates a new private `.migration/` directory with a named appsettings file, mounted secret files, and a separate Compose JSON reference. It does not change the original files, rotate keys, start containers, or write the database. Complete legacy connection strings (including password and TLS options) are retained as secret files; identical Redis strings are deduplicated. Original PostgreSQL database, user, password and bind mount are retained separately. Noncanonical Bootstrap IDs or noncanonical CSV grants retain their legacy indexed representation rather than being renamed. DML approval storage is not automatically switched to Redis. Review bootstrap behavior before starting: existing bootstrap declarations may reactivate a managed key, as before. A legacy declaration with an omitted grant continues to preserve the stored grant.

After backing up the old store and keys, stopping old workers, draining approvals and reconciling uncertain outcomes, review the staged configuration and complete the [non-root data and secret access preparation](#non-root-runtime-and-existing-data) before running:

```bash
cd /path/to/old-deployment
docker compose -f .migration/compose.json run --rm --no-deps hs-sql-agent config validate
docker compose -f .migration/compose.json up -d --wait
docker compose -f .migration/compose.json exec hs-sql-agent dotnet ToolBox.dll config doctor
```

The new reference deliberately binds the application to loopback and does not publish PostgreSQL/Redis ports. Review proxy/host routing, custom listener settings (not automatically supported), external networks, metrics routing, and any externally used ports before cutover. The new Redis reference uses a persistent directory; it cannot transfer an old container's in-memory state. Drain work and verify all applicable state before replacing Redis. The original data directory must already exist. Do not run the old and new application concurrently or delete the data directory. The migration output is private (directory mode 700, files 600); do not commit or export it. Invalid or missing original protection keys are rejected before publishing any output. A second invocation refuses to overwrite it. If a new attempt is required, move the old staged output securely first.

CI tests the old and new configuration shapes against the same compatible image and a persisted Admin Store; this is a configuration cutover test, not evidence that arbitrary historical images or schema versions can be upgraded directly. Follow the release-specific database migration/approval drain contract separately.
