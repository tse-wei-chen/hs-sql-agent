// Called only after the isolated demo smoke test proves no key was auto-issued.
// Exercise the same TypeScript transport as the browser against the real Host.
import { randomBytes } from "node:crypto";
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
