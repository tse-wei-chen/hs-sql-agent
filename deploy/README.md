# Deployment templates (develop)

These templates require an image built from compatible source; they do not target older published images. Application settings belong in JSON, infrastructure in Compose, and secrets in the private env file or a protected configuration provider.

## Fresh standalone

```bash
bash scripts/init-env.sh
docker compose -f docker-compose.yml -f docker-compose.build.yml up -d --build
```

The initializer copies the standalone sample into `appsettings.json` and generates exactly five independent random secrets in `.env` (mode 600). Edit JSON before starting if needed. To use a compatible versioned release image instead of compiling source, set `HSSQLAGENT_IMAGE=ghcr.io/tse-wei-chen/hs-sql-agent:<compatible-tag>` and run `docker compose up -d`. The local image tag is `hs-sql-agent:local`. Do not use the build overlay for a release image.

## Fresh distributed installation

```bash
bash scripts/init-env.sh --distributed
docker compose --env-file .env.distributed -f docker-compose.distributed.yml -f docker-compose.build.yml up -d --build
```

For a compatible published image, set `HSSQLAGENT_IMAGE` and omit the build overlay. This creates `appsettings.distributed.json` and `.env.distributed` with six secrets: the five protection/signing keys and one PostgreSQL password shared by the database container and the named Admin Store connection. PostgreSQL and Redis have health checks, persistent storage, and no published host ports. All six distributed capabilities explicitly reference the single Redis primary. This is a single-host reference deployment, not a highly available cluster or quorum-fenced Redis. Redis is isolated on the project network, with no password by default; for external or shared networks configure authentication and TLS separately. Both normal profiles share the host port and data root: do not run them simultaneously. Do not use a fresh initialization to migrate an existing Admin Store.

The application listener is loopback-only by default (8080); the demo uses 8081. For external access, configure the public URL, AllowedHosts, trusted reverse proxy/TLS and port mapping deliberately before exposing first-run signup. Use a least-privileged target database identity. Health checks use the existing anonymous first-run endpoint to confirm HTTP and Admin Store access; they are not full target-database, Redis or DML readiness proofs.

## Demo

```bash
bash scripts/init-demo.sh
docker compose -f docker-compose.demo.yml up -d --build
```

Isolated private `.demo/.env`, `.demo/appsettings.json`, read-only sample DB and independent Admin Store. No automatic MCP key is issued.

## Secrets and ordinary settings

Set JWT, HMAC and protection keys only in the secret file; optional secrets use canonical .NET configuration keys (for example `Connections__admin__Password`, `EnterpriseIdentity__ClientSecret`, `PasswordReset__SmtpPassword`, or named Bootstrap key/password paths). For a feature not enabled in JSON, do not add its secret. Mounting files at `/run/secrets` is supported by the image; for a file-only deployment use your own Compose environment/secret declarations instead of the example's required env-file bindings. Use protected secret storage in production. Never commit env files, mounted secrets or local appsettings. The sample requires canonical secret names and rejects an old short-name env file. Do not export conflicting environment variables. For optional secrets containing Compose interpolation characters, use Compose quoting rules or mounted files. Back up the data, signing keys and encryption keys securely. Preserve existing key IDs and key-ring entries.

## Existing deployments

The previous Compose mappings are preserved in `docker-compose.legacy.yml` and `docker-compose.distributed.legacy.yml`; legacy examples are in `deploy/legacy/`. These are temporary migration references, not recommended for fresh installs. Keep the original checkout and image tag available for rollback; pin the existing compatible image explicitly for distributed legacy deployment. Standalone legacy Compose retains its original source-build behavior. Do not combine legacy and new services in one Compose project.

Before migrating, stop the old deployment, drain outstanding DML approvals where applicable, back up the Admin Store and all original secrets, and inventory the effective settings. Move ordinary settings into the matching JSON template and copy the **original** secrets into canonical configuration paths (e.g. HMAC_KEY → McpKeySettings__HmacSecretKey). Preserve all previous key IDs, passwords, HMAC hashes and BootstrapId values; don't recreate the database. For distributed installations preserve the original database name/user/password and data volume; the fresh defaults are not a migration recipe. In particular, the postgres image does not change its existing user or password just because its environment changes. Remove stale indexed and inline connection overrides. Do not switch approval-store implementations while any approval is outstanding. Do not expose the service until its settings and connection checks have been verified. An automated conversion and comprehensive upgrade gate are planned separately; do not assume this manual checklist is a complete migration tool.

See [Hosting configuration](../backend/src/Modules/HsSqlAgent.Hosting/README.md) for named resources, references and key-per-file precedence.
