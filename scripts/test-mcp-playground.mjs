// Called only after the isolated demo smoke test proves no key was auto-issued.
// Exercise the same TypeScript transport as the browser against the real Host.
import { randomBytes } from "node:crypto";
import { spawnSync } from "node:child_process";
import { mkdtemp, readFile, writeFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import { McpPlaygroundClient } from "../frontend/app/lib/mcpPlayground.ts";

const origin = "http://127.0.0.1:8081";
const require = (condition, message) => {
  if (!condition) throw new Error(message);
};
async function admin(path, token, body) {
  const headers = { "Content-Type": "application/json" };
  if (token) headers.Authorization = `Bearer ${token}`;
  const response = await fetch(origin + "/api" + path, {
    method: body === undefined ? "GET" : "POST",
    headers,
    body: body === undefined ? undefined : JSON.stringify(body),
    redirect: "error",
    signal: AbortSignal.timeout(30_000),
  });
  require(response.ok, `Demo fixture API ${path} returned HTTP ${response.status}`);
  if (body !== undefined && ["/auth/sign-up", "/runtime/mcp-keys", "/runtime/management-api-keys"].includes(path)) {
    require(response.headers.get("cache-control")?.split(",").some(value => value.trim().toLowerCase() === "no-store"),
      "Credential issuance response did not enforce no-store.");
  }
  return response.json();
}

function transport(browserOrigin) {
  return (path, options) => {
    require(path === "/mcp", "Playground must use the fixed MCP endpoint");
    const headers = new Headers(options.headers);
    require(!headers.has("Authorization"), "Admin authorization must not enter MCP transport");
    headers.set("Origin", browserOrigin);
    return fetch(origin + path, { ...options, headers });
  };
}

async function expectDenied(key, browserOrigin, status) {
  const client = new McpPlaygroundClient(key, transport(browserOrigin));
  let denied = false;
  try {
    await client.connect();
  } catch (error) {
    denied = error instanceof Error && error.message === `MCP HTTP ${status}.`;
  } finally {
    client.disconnect();
  }
  require(denied, `Expected MCP HTTP ${status}`);
}

const auth = await admin("/auth/sign-up", null, {
  email: "playground-smoke@example.test",
  password: "Demo!" + randomBytes(24).toString("hex"),
});
require(typeof auth.accessToken === "string" && auth.accessToken.length > 0, "Demo fixture admin sign-up did not issue a token");
const databases = await admin("/DbManagement", auth.accessToken);
const database = databases.find(db => db.name === "Demo Sales");
require(database && Number.isInteger(database.id), "Demo Sales database was not found");
const issued = await admin("/runtime/mcp-keys", auth.accessToken, {
  name: "Playground smoke",
  dbManagementId: database.id,
  allowedTools: "execute_query_sql",
  corsAllowedOrigins: origin,
  expiresAt: new Date(Date.now() + 15 * 60_000).toISOString(),
});
require(typeof issued.plaintextKey === "string" && issued.plaintextKey.length > 0, "Demo fixture key was not issued");
const client = new McpPlaygroundClient(issued.plaintextKey, transport(origin));
try {
  await expectDenied(issued.plaintextKey, "https://unapproved.example.test", 403);
  const tools = await client.connect();
  require(tools.length === 1 && tools[0].name === "execute_query_sql", "Scoped tools/list did not match the explicitly granted tool");
  const result = await client.call("execute_query_sql", { sql: "SELECT COUNT(*) AS order_count FROM orders" });
  const data = result?.structuredContent;
  require(result?.isError !== true && data?.success === true, "Live MCP query did not succeed");
  require(data.rowCount === 1 && Number(data.rows?.[0]?.order_count) === 4, "Live MCP query did not return the expected demo order count");
} finally {
  client.disconnect();
  await admin(`/runtime/mcp-keys/${issued.id}/revoke`, auth.accessToken, {});
}
await expectDenied(issued.plaintextKey, origin, 401);
console.log("Live MCP playground: exact tool scope, real query, origin denial and revoked key denial passed.");


// Reuse the running demo Host and its human-admin fixture. The CLI itself must
// use only a separately issued, short-lived Management API key.
const definition = {
  format: "hs-sql-agent.custom-tool", schemaVersion: 1,
  name: "gitops_demo_orders", description: "Count demo orders",
  type: "Query", sqlTemplate: "SELECT COUNT(*) AS order_count FROM orders", parameters: [],
};
const created = await admin("/CustomSqlTool/import", auth.accessToken, { dbManagementId: database.id, definition });
const toolPath = "/CustomSqlTool/" + created.id;
const published = await admin(toolPath + "/publish", auth.accessToken, {});
require(Number.isInteger(published.publishedRevisionId), "GitOps fixture did not publish a revision");
const publishedExport = await admin(toolPath + "/export?revisionId=" + published.publishedRevisionId, auth.accessToken);

const management = await admin("/runtime/management-api-keys", auth.accessToken, {
  name: "GitOps smoke", expiresAt: new Date(Date.now() + 15 * 60_000).toISOString(),
  databaseIds: [database.id],
  permissions: ["/runtime/custom-tools.view", "/runtime/custom-tools.edit"],
});
require(typeof management.plaintextKey === "string" && Number.isInteger(management.key?.id), "GitOps fixture management key was not issued");
const directory = await mkdtemp(join(tmpdir(), "hsa-gitops-live-"));
const manifest = join(directory, "tools.json");
const plan = join(directory, "review.gitops-plan.json");
const stale = join(directory, "stale.gitops-plan.json");
const noop = join(directory, "noop.gitops-plan.json");
const cli = fileURLToPath(new URL("./custom-tool-gitops.mjs", import.meta.url));
const desired = { ...definition, sqlTemplate: "SELECT COUNT(*) AS customer_count FROM customers" };
const writeManifest = value => writeFile(manifest, JSON.stringify({
  format: "hs-sql-agent.gitops", schemaVersion: 1,
  tools: [{ toolId: created.id, dbManagementId: database.id, definition: value }],
}), { mode: 0o600 });
function gitops(expected, mode, ...args) {
  const result = spawnSync(process.execPath, [cli, mode, origin + "/api", ...args], {
    env: { ...process.env, HSSQLAGENT_MANAGEMENT_API_KEY: management.plaintextKey },
    encoding: "utf8", timeout: 90_000,
  });
  // Do not print subprocess output or errors containing arbitrary response data.
  require(result.status === expected, "Live GitOps CLI " + mode + " returned unexpected exit status " + result.status);
  return result.stdout + result.stderr;
}
const reviewed = async path => JSON.parse(await readFile(path, "utf8")).plans[0];
// A real MCP key is deliberately scoped to the published custom tool only.
// Use fresh sessions at each boundary so a cached tools/list cannot mask
// an accidentally exposed draft or a missed publication.
let customKey;
async function expectPublishedQuery(column, count) {
  const session = new McpPlaygroundClient(customKey.plaintextKey, transport(origin));
  try {
    const tools = await session.connect();
    require(tools.length === 1 && tools[0].name === definition.name,
      "GitOps fixture MCP tool scope changed");
    const result = await session.call(definition.name, {});
    require(result?.isError !== true && Array.isArray(result?.content) &&
      result.content.length === 1 && result.content[0].type === "text",
      "Published custom query did not return its JSON text result");
    const rows = JSON.parse(result.content[0].text);
    require(Array.isArray(rows) && rows.length === 1 &&
      Object.keys(rows[0]).length === 1 && Object.hasOwn(rows[0], column) &&
      Number(rows[0][column]) === count,
      "MCP execution did not use the expected published SQL");
  } finally {
    session.disconnect();
  }
}
try {
  customKey = await admin("/runtime/mcp-keys", auth.accessToken, {
    name: "GitOps publication smoke", dbManagementId: database.id,
    allowedTools: definition.name, corsAllowedOrigins: origin,
    expiresAt: new Date(Date.now() + 15 * 60_000).toISOString(),
  });
  require(typeof customKey.plaintextKey === "string" && Number.isInteger(customKey.id),
    "GitOps fixture MCP key was not issued");
  await expectPublishedQuery("order_count", 4);

  // Exercise real object bindings rather than accepting the manifest database ID as authority.
  const outsideDb = await admin("/DbManagement", auth.accessToken, {
    ...database, name: "GitOps outside scope", password: "",
  });
  require(outsideDb.id !== database.id, "GitOps boundary requires two distinct database records");
  const outsideDefinition = { ...definition, name: "gitops_outside_scope" };
  const outsideTool = await admin("/CustomSqlTool/import", auth.accessToken, {
    dbManagementId: outsideDb.id, definition: outsideDefinition,
  });
  const outsidePath = "/CustomSqlTool/" + outsideTool.id;
  const outsidePublished = await admin(outsidePath + "/publish", auth.accessToken, {});
  async function denyScoped(path, body) {
    const response = await fetch(origin + "/api" + path, {
      method: "POST", redirect: "error", signal: AbortSignal.timeout(30_000),
      headers: { "Content-Type": "application/json", "X-API-Key": management.plaintextKey },
      body: JSON.stringify(body),
    });
    require(response.status === 403, "Scoped GitOps unexpectedly admitted an excluded operation: " + response.status);
  }
  await denyScoped(toolPath + "/gitops/plan", { dbManagementId: outsideDb.id, definition });
  await denyScoped(outsidePath + "/gitops/plan", { dbManagementId: database.id, definition: outsideDefinition });
  // A draft inside the scope can still have a published revision outside it.
  const rebound = await fetch(origin + "/api" + outsidePath, {
    method: "PUT", redirect: "error", signal: AbortSignal.timeout(30_000),
    headers: { "Content-Type": "application/json", Authorization: "Bearer " + auth.accessToken },
    body: JSON.stringify({ ...outsidePublished, dbManagementId: database.id }),
  });
  require(rebound.ok, "Human draft rebind fixture failed");
  await denyScoped(outsidePath + "/gitops/plan", { dbManagementId: database.id, definition: outsideDefinition });
  await denyScoped(toolPath + "/gitops/apply", {
    dbManagementId: outsideDb.id, definition, planToken: "0".repeat(64),
  });
  await denyScoped(toolPath + "/publish", {});
  const outsideAfter = await admin(outsidePath, auth.accessToken);
  require(outsideAfter.dbManagementId === database.id &&
    outsideAfter.publishedRevisionId === outsidePublished.publishedRevisionId &&
    outsideAfter.sqlTemplate === outsideDefinition.sqlTemplate,
    "Denied requests changed the cross-scope tool");
  console.log("Scoped GitOps boundary: denied foreign manifest, forged binding, foreign published revision, apply and publication.");

  await writeManifest({ ...definition, description: "Stale competing edit" });
  gitops(0, "plan", manifest, stale);
  await writeManifest(desired);
  gitops(0, "plan", manifest, plan);
  const preview = await reviewed(plan);
  require(preview.action === "UpdateDraft" && preview.current.sqlTemplate === definition.sqlTemplate &&
    preview.desired.sqlTemplate === desired.sqlTemplate, "Live plan does not describe the expected draft change");
  require((await admin(toolPath + "/export", auth.accessToken)).sqlTemplate === definition.sqlTemplate,
    "Planning changed the saved draft");
  gitops(0, "apply", plan);

  require(gitops(1, "apply", stale).includes("Reviewed plan differs"), "CLI did not refuse the stale competing plan");
  const old = await reviewed(stale);
  const rejected = await fetch(origin + "/api" + toolPath + "/gitops/apply", {
    method: "POST", redirect: "error", signal: AbortSignal.timeout(30_000),
    headers: { "Content-Type": "application/json", "X-API-Key": management.plaintextKey },
    body: JSON.stringify({ dbManagementId: database.id, definition: old.desired, planToken: old.planToken }),
  });
  require(rejected.status === 409, "Real API did not reject the stale plan with 409");

  const saved = await admin(toolPath, auth.accessToken);
  require(saved.sqlTemplate === desired.sqlTemplate && saved.description === definition.description &&
    saved.status === published.status && saved.publishedRevisionId === published.publishedRevisionId,
    "GitOps changed the wrong draft fields or published identity");
  const revision = await admin(toolPath + "/export?revisionId=" + published.publishedRevisionId, auth.accessToken);
  require(revision.sqlTemplate === publishedExport.sqlTemplate && revision.description === publishedExport.description,
    "GitOps modified the published revision");
  gitops(0, "plan", manifest, noop);
  require((await reviewed(noop)).action === "NoChange", "Repeated reconciliation must be NoChange");
  gitops(0, "apply", noop);
  require((await admin(toolPath, auth.accessToken)).lastModifiedAt === saved.lastModifiedAt, "NoChange wrote the draft");

  // Both a successful draft apply and the refused stale apply must leave
  // actual agent calls on the original published definition.
  await expectPublishedQuery("order_count", 4);
  const republished = await admin(toolPath + "/publish", auth.accessToken, {});
  require(Number.isInteger(republished.publishedRevisionId) &&
    republished.publishedRevisionId !== published.publishedRevisionId,
    "Explicit publication did not create a new revision");
  await expectPublishedQuery("customer_count", 3);
} finally {
  await rm(directory, { recursive: true, force: true });
  const revoked = await fetch(origin + "/api/runtime/management-api-keys/" + management.key.id + "/revoke", {
    method: "POST", redirect: "error", signal: AbortSignal.timeout(30_000),
    headers: { Authorization: "Bearer " + auth.accessToken },
  });
  // Revoke the separate MCP credential as well, including on assertion failure.
  if (customKey?.id) await admin(`/runtime/mcp-keys/${customKey.id}/revoke`, auth.accessToken, {});
  require(revoked.status === 204, "GitOps fixture management key revocation failed");
}
console.log("Live GitOps: management-key CLI, stale plan refusal, no-op and actual MCP publication isolation passed.");
