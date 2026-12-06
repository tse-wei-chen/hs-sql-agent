import assert from "node:assert/strict";
import { chromium } from "playwright";

const [mode, origin, prefix] = process.argv.slice(2);
assert.ok(["builtin", "host"].includes(mode));
assert.equal(new URL(origin).hostname, "127.0.0.1");
const browser = await chromium.launch({ headless: true });
try {
  // Only the loopback fixture uses a generated self-signed TLS certificate.
  const context = await browser.newContext({ ignoreHTTPSErrors: mode === "builtin",
    viewport: { width: 1440, height: 1000 } });
  const page = await context.newPage();
  page.setDefaultTimeout(20000);
  const escaped = [];
  const pageErrors = [];
  page.on("pageerror", error => pageErrors.push(error.message));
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
    assert.equal(await nav.getByRole("link", { name: "Databases", exact: true }).getAttribute("href"),
      prefix + databases);
    return response;
  }

  if (mode === "builtin") {
    const password = process.env.HSSQLAGENT_SMOKE_PASSWORD;
    assert.ok(password, "fixture password required");
    await page.goto(at(databases));
    await page.waitForURL(at("/login"));
    await visible(page.getByRole("heading", { name: "HS Admin Panel" }));
    await page.locator("#email").fill("mounted-ui@example.test");
    await page.locator("#password").fill(password);
    await page.getByRole("button", { name: "Login", exact: true }).click();
    await page.waitForURL(at("/home"));
    await visible(nav.getByRole("link", { name: "Databases", exact: true }));
    const response = dbResponse();
    await nav.getByRole("link", { name: "Databases", exact: true }).click();
    await checkDatabasePage(response);
    const keys = await storageKeys();
    assert.ok(keys.includes("hs-sql-agent:" + prefix + "/:accessToken"));
    assert.ok(keys.includes("hs-sql-agent:" + prefix + "/:refreshToken"));
    assert.ok(!keys.includes("accessToken") && !keys.includes("refreshToken"), "root credentials leaked");
    const reload = dbResponse();
    await page.reload();
    await checkDatabasePage(reload);
  } else {
    await page.goto(at(databases));
    await page.waitForURL(at("/403"));
    await visible(page.getByRole("heading", { name: "403" }));
    assert.equal((await context.request.post(origin + "/test-only/sign-in/reader")).status(), 204);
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
    const writer = dbResponse();
    await page.goto(at(databases));
    await checkDatabasePage(writer);
    await page.locator("#name").fill("Browser mounted database");
    await page.getByRole("combobox").click();
    await page.getByRole("option", { name: "SQLite", exact: true }).click();
    await page.locator("#database").fill("browser-target.db");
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
} finally {
  await browser.close();
}
