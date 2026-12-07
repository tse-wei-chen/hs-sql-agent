import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { once } from "node:events";
import fs from "node:fs/promises";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { fileURLToPath } from "node:url";

const script = fileURLToPath(new URL("./custom-tool-gitops.mjs", import.meta.url));
const definition = { format: "hs-sql-agent.custom-tool", schemaVersion: 1,
  name: "find_customer", description: "Find customer", type: "Query",
  sqlTemplate: "SELECT id FROM customers WHERE id = {{id}}", parameters: [{ name: "id", type: "number" }] };

async function fixture(t) {
  const directory = await fs.mkdtemp(path.join(os.tmpdir(), "hsa-gitops-"));
  const calls = [];
  let stale = false;
  const server = http.createServer(async (req, res) => {
    let body = "";
    for await (const part of req) body += part;
    const request = JSON.parse(body);
    const id = Number(req.url.split("/")[3]);
    const action = req.url.split("/").at(-1);
    calls.push({ id, action, request });
    if (req.headers["x-api-key"] !== "fixture-management-key") { res.writeHead(401).end(); return; }
    const plan = { toolId: id, dbManagementId: request.dbManagementId, action: "UpdateDraft",
      planToken: (stale && id === 2 ? "B" : "A").repeat(64),
      current: { ...definition, description: "Old" }, desired: request.definition,
      status: "Published", publishedRevisionId: 7 };
    if (action === "apply" && request.planToken !== plan.planToken) { res.writeHead(409).end(); return; }
    res.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify(plan));
  });
  server.listen(0, "127.0.0.1");
  await once(server, "listening");
  t.after(async () => { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); await fs.rm(directory, { recursive: true, force: true }); });
  const base = "http://127.0.0.1:" + server.address().port + "/api";
  const manifest = path.join(directory, "manifest.json");
  const plan = path.join(directory, "reviewed.json");
  const entries = [1, 2].map(toolId => ({ toolId, dbManagementId: 3, definition }));
  const writeManifest = tools => fs.writeFile(manifest, JSON.stringify({ format: "hs-sql-agent.gitops", schemaVersion: 1, tools }));
  await writeManifest(entries);
  const run = (...args) => new Promise((resolve, reject) => {
    const child = spawn(process.execPath, [script, ...args], { env: { ...process.env, HSSQLAGENT_MANAGEMENT_API_KEY: "fixture-management-key" } });
    let output = "";
    child.stdout.on("data", chunk => output += chunk);
    child.stderr.on("data", chunk => output += chunk);
    child.on("error", reject);
    child.on("close", code => resolve({ code, output }));
  });
  return { base, manifest, plan, calls, entries, writeManifest, run, makeStale: () => { stale = true; } };
}

test("plan writes private reviewed output; apply preflights all entries before writes", async t => {
  const f = await fixture(t);
  const preview = await f.run("plan", f.base, f.manifest, f.plan);
  assert.equal(preview.code, 0, preview.output);
  assert.equal((await fs.stat(f.plan)).mode & 0o777, 0o600);
  assert.deepEqual(f.calls.map(x => x.action), ["plan", "plan"]);
  const applied = await f.run("apply", f.base, f.plan);
  assert.equal(applied.code, 0, applied.output);
  assert.deepEqual(f.calls.map(x => x.action), ["plan", "plan", "plan", "plan", "apply", "apply"]);
  assert.equal(f.calls.at(-1).request.planToken, "A".repeat(64));
  assert(!applied.output.includes("fixture-management-key"));
  assert(!applied.output.includes(definition.sqlTemplate));
});

test("stale second entry refuses before any apply", async t => {
  const f = await fixture(t);
  assert.equal((await f.run("plan", f.base, f.manifest, f.plan)).code, 0);
  f.makeStale();
  assert.equal((await f.run("apply", f.base, f.plan)).code, 1);
  assert(f.calls.every(x => x.action === "plan"));
});

test("duplicate local tool IDs are rejected before network access", async t => {
  const f = await fixture(t);
  await f.writeManifest([f.entries[0], f.entries[0]]);
  assert.equal((await f.run("plan", f.base, f.manifest, f.plan)).code, 1);
  assert.equal(f.calls.length, 0);
});

test("reviewed output cannot be overwritten or applied to another API base", async t => {
  const f = await fixture(t);
  assert.equal((await f.run("plan", f.base, f.manifest, f.plan)).code, 0);
  const original = await fs.readFile(f.plan, "utf8");
  assert.equal((await f.run("plan", f.base, f.manifest, f.plan)).code, 1);
  assert.equal(await fs.readFile(f.plan, "utf8"), original);
  const count = f.calls.length;
  assert.equal((await f.run("apply", f.base.replace("/api", "/other/api"), f.plan)).code, 1);
  assert.equal(f.calls.length, count);
});
