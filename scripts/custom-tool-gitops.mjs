#!/usr/bin/env node
import fs from "node:fs";
import { isDeepStrictEqual } from "node:util";

class ContractError extends Error {}
const refuse = message => { throw new ContractError(message); };
const validId = value => Number.isInteger(value) && value > 0 && value <= 2147483647;
const object = value => value !== null && typeof value === "object" && !Array.isArray(value);

function readJson(file, maxSize) {
  if (!fs.statSync(file).isFile() || fs.statSync(file).size > maxSize)
    refuse("Input must be a regular JSON file within the size limit.");
  return JSON.parse(fs.readFileSync(file, "utf8"));
}

function apiBase(value) {
  const url = new URL(value);
  if (url.username || url.password || url.search || url.hash ||
      (url.protocol !== "https:" && !(url.protocol === "http:" &&
       ["localhost", "127.0.0.1", "[::1]"].includes(url.hostname))))
    refuse("Use HTTPS or loopback HTTP with an explicit Admin API base and no credentials in the URL.");
  const base = url.href.replace(/\/+$/, "");
  if (!base.endsWith("/api")) refuse("The Admin API base must end in /api.");
  return base;
}

function checkEntries(entries, check) {
  if (!Array.isArray(entries) || entries.length < 1 || entries.length > 20)
    refuse("Expected 1 to 20 tools.");
  const ids = new Set();
  for (const entry of entries) {
    if (!object(entry) || !validId(entry.toolId) || !validId(entry.dbManagementId) ||
        !check(entry) || ids.has(entry.toolId))
      refuse("Invalid or duplicate tool mapping in input.");
    ids.add(entry.toolId);
  }
}

function portable(value) {
  return object(value) && value.format === "hs-sql-agent.custom-tool" && value.schemaVersion === 1;
}

function isPlan(entry) {
  return portable(entry.current) && portable(entry.desired) &&
    ["NoChange", "UpdateDraft"].includes(entry.action) &&
    typeof entry.planToken === "string" && /^[A-F0-9]{64}$/.test(entry.planToken);
}

async function call(base, key, entry, action, definition) {
  const body = { dbManagementId: entry.dbManagementId, definition };
  if (action === "apply") body.planToken = entry.planToken;
  const result = await fetch(base + "/CustomSqlTool/" + entry.toolId + "/gitops/" + action, {
    method: "POST", redirect: "error", signal: AbortSignal.timeout(60000),
    headers: { "Content-Type": "application/json", "X-API-Key": key },
    body: JSON.stringify(body)
  });
  if (!result.ok) refuse("Tool " + entry.toolId + " " + action + " rejected (HTTP " + result.status + ").");
  const plan = await result.json();
  if (!object(plan) || !isPlan(plan) || plan.toolId !== entry.toolId || plan.dbManagementId !== entry.dbManagementId)
    refuse("Unexpected response for tool " + entry.toolId + ".");
  return plan;
}

async function main() {
  const [mode, baseArg, input, output] = process.argv.slice(2);
  if (!baseArg || !input || !["plan", "apply"].includes(mode) ||
      process.argv.length !== (mode === "plan" ? 6 : 5))
    refuse("Usage: node scripts/custom-tool-gitops.mjs plan API_BASE MANIFEST PLAN_FILE | apply API_BASE PLAN_FILE");
  const base = apiBase(baseArg);
  const key = process.env.HSSQLAGENT_MANAGEMENT_API_KEY;
  if (!key) refuse("Set HSSQLAGENT_MANAGEMENT_API_KEY through protected environment injection.");
  const document = readJson(input, mode === "plan" ? 8 * 1024 * 1024 : 32 * 1024 * 1024);
  if (mode === "plan") {
    if (!object(document) || document.format !== "hs-sql-agent.gitops" || document.schemaVersion !== 1 ||
        Object.keys(document).some(k => !["format", "schemaVersion", "tools"].includes(k)))
      refuse("Unsupported manifest format.");
    checkEntries(document.tools, entry => portable(entry.definition) &&
      Object.keys(entry).every(k => ["toolId", "dbManagementId", "definition"].includes(k)));
    const plans = [];
    for (const entry of document.tools) plans.push(await call(base, key, entry, "plan", entry.definition));
    // No SQL, credentials or raw server responses in CI stdout.
    fs.writeFileSync(output, JSON.stringify({ format: "hs-sql-agent.gitops-plan", schemaVersion: 1,
      apiBase: base, plans }, null, 2) + "\n", { mode: 0o600, flag: "wx" });
    console.log("Planned " + plans.length + " tools; " + plans.filter(x => x.action === "UpdateDraft").length +
      " draft changes. Review the private plan before apply.");
    return;
  }
  if (!object(document) || document.format !== "hs-sql-agent.gitops-plan" || document.schemaVersion !== 1 ||
      document.apiBase !== base) refuse("Plan format or destination does not match.");
  checkEntries(document.plans, isPlan);
  // Preflight every reviewed entry before making any mutation. Do not replace
  // the reviewed token with a newer one. The server also checks each apply.
  for (const reviewed of document.plans) {
    const actual = await call(base, key, reviewed, "plan", reviewed.desired);
    if (!isDeepStrictEqual(actual, reviewed))
      refuse("Reviewed plan differs for tool " + reviewed.toolId + ". Plan again.");
  }
  let confirmed = 0;
  try {
    for (const reviewed of document.plans) {
      const applied = await call(base, key, reviewed, "apply", reviewed.desired);
      if (!isDeepStrictEqual(applied, reviewed)) refuse("Unexpected apply response. Inspect the target.");
      confirmed++;
      console.log("Tool " + reviewed.toolId + ": " + applied.action);
    }
  } catch (error) {
    // A network failure or audit failure can occur after persistence. Never
    // promise rollback, automatically retry or claim a failed call wrote nothing.
    console.error("Stopped after " + confirmed + " confirmed responses. Inspect target drafts before replanning.");
    throw error;
  }
}

try {
  await main();
} catch (error) {
  console.error(error instanceof ContractError ? error.message : "GitOps refused or interrupted; inspect input and target privately.");
  process.exitCode = 1;
}
