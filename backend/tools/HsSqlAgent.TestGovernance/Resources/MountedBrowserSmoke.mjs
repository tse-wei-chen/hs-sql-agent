import assert from "node:assert/strict";
import { chromium } from "playwright";

const [mode, origin, prefix] = process.argv.slice(2);
assert.ok(["builtin", "host"].includes(mode));
assert.equal(new URL(origin).hostname, "127.0.0.1");
const browser = await chromium.launch({ headless: true });
let page;
let stage = "browser startup";
const escaped = [];
const pageErrors = [];
const browserErrors = [];
const failedRequests = [];
// The fixture uses generated credentials; never log request/response bodies,
// headers, URL queries, browser storage values or form input values.
const safePath = value => {
  const url = new URL(value);
  return url.origin === origin ? url.pathname : url.origin + url.pathname;
};
const safeError = value => String(value)
  .replace(/https?:\/\/[^\s"'<>]+/g, value => {
    try { return safePath(value); } catch { return "[url]"; }
  })
  .replace(/(?:Bearer\s+)?[A-Za-z0-9_-]{24,}\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+/g, "[token]")
  .replace(/Smoke![0-9A-F]+/g, "[fixture password]")
  .slice(0, 500);
try {
  // Only the loopback fixture uses a generated self-signed TLS certificate.
  const context = await browser.newContext({ ignoreHTTPSErrors: mode === "builtin",
    viewport: { width: 1440, height: 1000 } });
  page = await context.newPage();
  page.setDefaultTimeout(20000);
  page.on("pageerror", error => {
    const message = safeError(error.message);
    pageErrors.push(message);
    console.error("Browser page error: " + message);
  });
  page.on("console", message => {
    if (message.type() === "error" || message.type() === "warning")
      browserErrors.push(safeError(message.text()));
  });
  page.on("requestfailed", request => {
    failedRequests.push(request.method() + " " + safePath(request.url()) + " " +
      (request.failure()?.errorText ?? "failed"));
  });
  page.on("response", response => {
    if (response.status() >= 400)
      failedRequests.push(response.status() + " " + response.request().method() + " " + safePath(response.url()));
  });
  page.on("request", request => {
    const url = new URL(request.url());
    if (url.origin === origin && /^\/(api|_nuxt)(\/|$)/i.test(url.pathname))
      escaped.push(url.pathname);
  });
  const at = path => origin + prefix + path;
  const nav = page.getByRole("navigation", { name: "Administration" });
  const databases = "/runtime/db-management";
  const dbApi = prefix + "/api/DbManagement";
  const dbResponse = (method = "GET") => page.waitForResponse(response =>
    new URL(response.url()).origin === origin &&
    new URL(response.url()).pathname === dbApi && response.request().method() === method);
  const visible = locator => locator.waitFor({ state: "visible" });
  const storageKeys = () => page.evaluate(() => Object.keys(localStorage));
  async function checkDatabasePage(responsePromise) {
    const response = await responsePromise;
    assert.equal(response.status(), 200, "database API response");
    await page.waitForURL(at(databases));
    await visible(page.getByText("Registered Database Connections", { exact: true }));
    assert.equal(await page.locator('meta[name="hs-sql-agent-base"]').getAttribute("content"), prefix + "/",
      "hydrated database page must retain the public mount marker");
    if (mode === "host")
      assert.equal(await page.locator('meta[name="hs-sql-agent-auth"]').getAttribute("content"), "host");
    assert.equal(await nav.getByRole("link", { name: "Databases", exact: true }).getAttribute("href"),
      prefix + databases);
    return response;
  }

  if (mode === "builtin") {
    const password = process.env.HSSQLAGENT_SMOKE_PASSWORD;
    assert.ok(password, "fixture password required");
    stage = "anonymous built-in deep link and login rendering";
    await context.addInitScript(({ prefix }) => {
      // Simulate the old release's mounted credentials without re-seeding on reload.
      if (sessionStorage.getItem("legacy-fixture-seeded")) return;
      for (const key of ["accessToken", "refreshToken", "permissions", "userEmail", "userName"]) {
        localStorage.setItem("hs-sql-agent:" + prefix + "/:" + key, "obsolete-fixture");
      }
      sessionStorage.setItem("hs-sql-agent:" + prefix + "/:mfaToken", "obsolete-fixture");
      sessionStorage.setItem("legacy-fixture-seeded", "1");
    }, { prefix });
    await page.goto(at(databases));
    await page.waitForURL(at("/login"));
    await visible(page.getByRole("heading", { name: "HS Admin Panel" }));
    assert.equal(await page.locator('meta[name="hs-sql-agent-base"]').getAttribute("content"), prefix + "/",
      "hydrated login must retain the public mount marker");
    stage = "built-in form login";
    await page.locator("input#email").fill("mounted-ui@example.test");
    await page.locator("input#password").fill(password);
    await page.getByLabel("Remember me", { exact: true }).check();
    await page.getByRole("button", { name: "Login", exact: true }).click();
    await page.waitForURL(at("/home"));
    await visible(nav.getByRole("link", { name: "Databases", exact: true }));
    stage = "built-in database navigation and reload";
    const response = dbResponse();
    await nav.getByRole("link", { name: "Databases", exact: true }).click();
    await checkDatabasePage(response);
    const authKeys = () => page.evaluate(() =>
      [...Object.keys(localStorage), ...Object.keys(sessionStorage)]
        .filter(key => /(?:accessToken|refreshToken|permissions|userEmail|userName|mfaToken)$/.test(key)));
    assert.deepEqual(await authKeys(), [], "web storage contains authentication artifacts");
    const cookie = (await context.cookies()).find(value => value.name.startsWith("hs-sql-agent.browser."));
    assert.ok(cookie?.httpOnly && cookie.secure && cookie.sameSite === "Strict");
    assert.equal(cookie.path, prefix + "/api");
    assert.ok(cookie.expires > Date.now() / 1000, "Remember Me did not persist the cookie");
    const headers = await (await response).request().allHeaders();
    assert.equal(headers.authorization, undefined);
    assert.equal(headers["x-hssqlagent-ui"], "1");
    assert.ok(!(await page.evaluate(() => document.cookie)).includes(cookie.name));
    const reload = dbResponse();
    await page.reload();
    await checkDatabasePage(reload);
    assert.deepEqual(await authKeys(), []);

    stage = "persistent cookie in fresh browser context and revoked-session denial";
    const state = await context.storageState();
    const restoredContext = await browser.newContext({
      ignoreHTTPSErrors: true, storageState: { cookies: state.cookies, origins: [] },
    });
    try {
      const restoredPage = await restoredContext.newPage();
      await restoredPage.goto(at(databases));
      await visible(restoredPage.getByText("Registered Database Connections", { exact: true }));
      await restoredPage.getByRole("button", { name: /mounted-ui/i }).click();
      await restoredPage.getByText("Log out", { exact: true }).click();
      await restoredPage.waitForURL(at("/login"));
      // The first context still holds its original cookie bytes, now revoked.
      await page.reload();
      await page.waitForURL(at("/login"));
      assert.deepEqual(await authKeys(), []);
    } finally { await restoredContext.close(); }
  } else {
    stage = "anonymous host deep link";
    await page.goto(at(databases));
    await page.waitForURL(at("/403"));
    await visible(page.getByRole("heading", { name: "403" }));
    assert.equal((await context.request.post(origin + "/test-only/sign-in/reader")).status(), 204);
    stage = "host reader navigation and permissions";
    const reader = dbResponse();
    await page.goto(at("/"));
    await checkDatabasePage(reader);
    await visible(page.getByText("Cookie smoke", { exact: true }));
    assert.deepEqual(await nav.getByRole("link").allTextContents(), ["Databases"]);
    await page.getByRole("button", { name: "Create Connection", exact: true }).waitFor({ state: "hidden" });
    await page.goto(at("/runtime/mcp-keys"));
    await page.waitForURL(at("/403"));
    await visible(page.getByRole("heading", { name: "403" }));

    assert.equal((await context.request.post(origin + "/test-only/sign-in/writer")).status(), 204);
    stage = "host writer database creation and reload";
    const writer = dbResponse();
    await page.goto(at(databases));
    await checkDatabasePage(writer);
    await page.locator("#name").fill("Browser mounted database");
    await page.getByRole("combobox").click();
    await page.getByRole("option", { name: "SQLite", exact: true }).click();
    await page.locator("input#database").fill("browser-target.db");
    const mutation = dbResponse("POST");
    await page.getByRole("button", { name: "Create Connection", exact: true }).click();
    const saved = await mutation;
    assert.ok(saved.ok(), "actual browser mutation must succeed");
    const headers = await saved.request().allHeaders();
    assert.equal(headers["x-hssqlagent-ui"], "1");
    assert.equal(headers.origin, origin);
    assert.equal(headers.authorization, undefined);
    await visible(page.getByText("Browser mounted database", { exact: true }));
    const reload = dbResponse();
    await page.reload();
    await checkDatabasePage(reload);
    await visible(page.getByText("Browser mounted database", { exact: true }));
    assert.ok(!(await storageKeys()).some(key => /(?:accessToken|refreshToken|permissions)$/.test(key)),
      "host mode persisted local identity credentials or grants");
  }
  assert.deepEqual(escaped, [], "browser requested root API or Nuxt assets");
  assert.deepEqual(pageErrors, [], "uncaught browser errors");
  console.log("Mounted Chromium browser smoke passed: " + mode);
} catch (error) {
  console.error("Mounted Chromium failure (" + mode + "): " + stage);
  if (page) {
    console.error("Current path: " + safePath(page.url()));
    console.error("Visible page text: " + safeError(await page.locator("body").innerText({ timeout: 2000 }).catch(() => "")));
    console.error("Document base marker: " + await page.locator('meta[name="hs-sql-agent-base"]').getAttribute("content", { timeout: 2000 }).catch(() => "[missing]"));
  }
  console.error("Root requests:", escaped);
  console.error("Failed requests:", failedRequests.slice(-30));
  console.error("Browser console:", browserErrors.slice(-20));
  console.error("Uncaught page errors:", pageErrors.slice(-20));
  throw error;
} finally {
  await browser.close();
}
