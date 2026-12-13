# Bearer session cutover during a browser-cookie upgrade

The Admin UI no longer stores JWT credentials in Web Storage. Clearing browser storage is not server-side revocation of previously issued JWTs. Historical UI tokens and explicit Bearer API clients used the same session model, so their original consumer cannot be determined reliably.

By default the existing Bearer API remains compatible. For deployments that want to require Bearer reauthentication at an upgrade boundary, set `JwtSettings:BearerSessionNotBeforeUtc` (environment variable `JwtSettings__BearerSessionNotBeforeUtc`) to the intended UTC cutover instant, for example `2026-12-10T03:00:00Z`. The setting is optional; null disables the cutoff. All Bearer sessions created before the cutoff, including API clients, are denied for both access and refresh. JWT rotation does not change the original session creation timestamp. A fresh authenticated sign-in creates a new session. Existing browser-cookie sessions, host-owned authentication, management keys and MCP keys are not affected by this setting.

Deployment procedure:

1. Coordinate the upgrade across all instances; stop old binaries before activating the new policy. Do not mix old and new auth-runtime cache key versions in a rolling deployment.
2. Choose a UTC cutover at or before the planned reauthentication time and configure the same value on every instance. A future cutoff also rejects newly created Bearer sessions until that instant.
3. Restart with the new configuration, then reauthenticate explicit Bearer clients. Verify a pre-cutover access token and its refresh token both fail, and a newly authenticated client works.
4. Keep the cutoff configured until old sessions have expired or been explicitly revoked. This admission policy does not mutate or delete historical session rows. Removing or lowering the cutoff early can allow otherwise valid old tokens again. For permanent revocation, use account session revocation or a coordinated JWT signing-key rotation according to the deployment's credential policy.

The Admin UI requires no JWT migration or token exchange. Users without an existing valid browser cookie sign in again. Do not infer session origin from User-Agent, IP address, or the presence of old Web Storage keys.
