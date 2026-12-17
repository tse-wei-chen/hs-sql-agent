import assert from "node:assert/strict";
import { createHash } from "node:crypto";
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
const cspViolations = [];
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
  .split(process.env.HSSQLAGENT_SMOKE_RECOVERY_CODE || "\\u0000").join("[fixture recovery code]")
  .slice(0, 500);
try {
  // Only the loopback fixture uses a generated self-signed TLS certificate.
  const context = await browser.newContext({ ignoreHTTPSErrors: mode === "builtin",
    viewport: { width: 1440, height: 1000 } });
  await context.exposeBinding("recordAdminCspViolation", (_, directive) => cspViolations.push(directive));
  await context.addInitScript(({ origin }) => {
    if (location.origin !== origin) return;
    document.addEventListener("securitypolicyviolation", event => {
      if (event.disposition === "enforce")
        void window.recordAdminCspViolation(event.effectiveDirective);
    });
  }, { origin });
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
    const legacyName = "hs-sql-agent.browser." + createHash("sha256").update(prefix).digest("hex");
    const legacyCookie = { name: legacyName, value: "obsolete-fixture", domain: new URL(origin).hostname,
      path: prefix + "/api", httpOnly: true, secure: true, sameSite: "Strict", expires: Math.floor(Date.now() / 1000) + 3600 };
    const unrelatedCookie = { ...legacyCookie, name: "unrelated-host-fixture", path: "/" };
    await context.addCookies([legacyCookie, unrelatedCookie]);
    await context.addInitScript(({ prefix, origin }) => {
      // Only the Admin UI origin owns this legacy storage fixture.
      if (location.origin !== origin || sessionStorage.getItem("legacy-fixture-seeded")) return;
      for (const key of ["accessToken", "refreshToken", "permissions", "userEmail", "userName"]) {
        localStorage.setItem("hs-sql-agent:" + prefix + "/:" + key, "obsolete-fixture");
      }
      sessionStorage.setItem("hs-sql-agent:" + prefix + "/:mfaToken", "obsolete-fixture");
      sessionStorage.setItem("legacy-fixture-seeded", "1");
    }, { prefix, origin });
    await page.goto(at(databases));
    await page.waitForURL(at("/login"));
    await visible(page.getByRole("heading", { name: "HS Admin Panel" }));
    assert.equal(await page.locator('meta[name="hs-sql-agent-base"]').getAttribute("content"), prefix + "/",
      "hydrated login must retain the public mount marker");
    assert.ok(!(await context.cookies()).some(value => value.name === legacyName),
      "obsolete v1 cookie survived bootstrap");
    assert.ok((await context.cookies()).some(value => value.name === unrelatedCookie.name),
      "upgrade cleanup removed an unrelated host cookie");
    stage = "built-in form login";
    await page.locator("input#email").fill("mounted-ui@example.test");
    await page.locator("input#password").fill(password);
    assert.equal(await page.getByLabel("Remember me", { exact: true }).isChecked(), false);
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
    assert.equal(cookie.path, prefix + "/api/auth/browser");
    assert.ok(cookie.expires > Date.now() / 1000, "Remember Me did not persist the cookie");
    const headers = await (await response).request().allHeaders();
    assert.ok(headers.authorization?.startsWith("Bearer "), "business API omitted the memory access token");
    assert.ok(!(headers.cookie ?? "").includes(cookie.name), "refresh cookie reached a business API");
    assert.equal(headers["x-hssqlagent-ui"], "1");
    assert.ok(!(await page.evaluate(() => document.cookie)).includes(cookie.name));
    // A leftover v1 cookie must also be removed while v2 is authenticated.
    await context.addCookies([legacyCookie]);
    const reload = dbResponse();
    const refreshOnReload = page.waitForResponse(response => response.url() === origin + prefix + "/api/auth/browser/refresh");
    await page.reload();
    await checkDatabasePage(reload);
    const renewed = await refreshOnReload;
    assert.equal(renewed.status(), 200, "reload did not exchange the refresh cookie");
    const renewedBody = await renewed.json();
    assert.ok(typeof renewedBody.accessToken === "string" && !("refreshToken" in renewedBody));
    assert.ok(!(await context.cookies()).some(value => value.name === legacyName),
      "obsolete v1 cookie survived authenticated refresh");
    assert.ok((await context.cookies()).some(value => value.name === cookie.name),
      "upgrade cleanup removed the active v2 cookie");
    assert.deepEqual(await authKeys(), []);

    // A quiet page must not silently keep the durable idle deadline alive.
    // Use a separate page and a virtual five-minute timer advance; the server
    // clock and cookie expiry remain real, and no fixture credential is logged.
    if (origin.startsWith("https:")) {
      stage = "idle dashboard does not poll authenticated APIs";
      const idlePage = await context.newPage();
      try {
        await idlePage.clock.install();
        await idlePage.goto(at("/home"));
        await idlePage.waitForURL(at("/home"));
        await visible(idlePage.getByRole("navigation", { name: "Administration" }));
        await idlePage.waitForLoadState("networkidle");
        const backgroundRequests = [];
        idlePage.on("request", request => {
          const url = new URL(request.url());
          if (url.origin === origin && url.pathname.startsWith(prefix + "/api/"))
            backgroundRequests.push(request.method() + " " + url.pathname);
        });
        await idlePage.clock.fastForward(5 * 60 * 1000);
        await idlePage.waitForLoadState("networkidle");
        assert.deepEqual(backgroundRequests, [], "idle dashboard issued background Admin API requests");
        console.log("Idle dashboard: five virtual minutes without authenticated API polling.");
      } finally { await idlePage.close(); }
    }

    stage = "browser mutation CSRF boundary";
    const logoutPath = prefix + "/api/auth/browser/sign-out";
    const missingMarker = await page.evaluate(async path =>
      (await fetch(path, { method: "POST", credentials: "same-origin" })).status, logoutPath);
    assert.ok([401, 403].includes(missingMarker), "same-origin mutation without UI marker was accepted");
    if (origin.startsWith("https:")) {
      const foreign = await context.newPage();
      try {
        await foreign.route("https://untrusted.example.test/", route => route.fulfill({
          contentType: "text/html",
          body: '<form method="POST" action="' + origin + logoutPath + '"><button>Submit</button></form>',
        }));
        await foreign.goto("https://untrusted.example.test/");
        const attempt = foreign.waitForResponse(response => response.url() === origin + logoutPath);
        await foreign.getByRole("button", { name: "Submit" }).click();
        const denied = await attempt;
        assert.ok([401, 403].includes(denied.status()), "cross-site logout was accepted");
        const sent = await denied.request().allHeaders();
        assert.equal(sent.origin, "https://untrusted.example.test");
        assert.ok(!(sent.cookie ?? "").includes(cookie.name), "Strict cookie crossed site boundary");
      } finally { await foreign.close(); }
    }
    const stillValid = await page.evaluate(async path =>
      (await fetch(path, { headers: { "X-HsSqlAgent-Ui": "1" } })).status,
      prefix + "/api/auth/browser/session");
    assert.equal(stillValid, 200, "rejected CSRF changed the authenticated session");

    stage = "persistent cookie in fresh browser context and cross-tab logout";
    const state = await context.storageState();
    const restoredContext = await browser.newContext({
      ignoreHTTPSErrors: true, storageState: { cookies: state.cookies, origins: [] },
    });
    try {
      const restoredPage = await restoredContext.newPage();
      await restoredPage.goto(at(databases));
      await visible(restoredPage.getByText("Registered Database Connections", { exact: true }));
      // A copied storage snapshot represents a restart, not two independent
      // clients entitled to reuse the same rotating credential. Transfer only
      // the newly rotated cookie back before exercising same-context tabs.
      const rotated = (await restoredContext.cookies()).find(value => value.name.startsWith("hs-sql-agent.browser."));
      assert.ok(rotated);
      await context.addCookies([rotated]);
      const sibling = await context.newPage();
      try {
        await sibling.goto(at(databases));
        await visible(sibling.getByText("Registered Database Connections", { exact: true }));
        const invalidated = page.waitForURL(at("/login"));
        await sibling.getByRole("button", { name: /mounted-ui/i }).click();
        await sibling.getByText("Log out", { exact: true }).click();
        await sibling.waitForURL(at("/login"));
        await invalidated; // BroadcastChannel must clear the first tab without a manual reload.
        assert.ok(!(await context.cookies()).some(value => value.name.startsWith("hs-sql-agent.browser.")),
          "logout left the persistent refresh cookie behind");
        // Independent context retains the original cookie, now revoked on the server.
        await restoredPage.reload();
        await restoredPage.waitForURL(at("/login"));
        assert.ok(!(await restoredContext.cookies()).some(value => value.name.startsWith("hs-sql-agent.browser.")),
          "terminal refresh rejection left an invalid cookie behind");
        assert.deepEqual(await authKeys(), []);
      } finally { await sibling.close(); }
    } finally { await restoredContext.close(); }

    stage = "unchecked Remember Me session cookie";
    await visible(page.getByRole("heading", { name: "HS Admin Panel" }));
    assert.equal(await page.getByLabel("Remember me", { exact: true }).isChecked(), false);
    await page.locator("input#email").fill("mounted-ui@example.test");
    await page.locator("input#password").fill(password);
    await page.getByRole("button", { name: "Login", exact: true }).click();
    await page.waitForURL(at("/home"));
    const transient = (await context.cookies()).find(value => value.name.startsWith("hs-sql-agent.browser."));
    assert.ok(transient?.httpOnly && transient.secure && transient.sameSite === "Strict");
    assert.equal(transient.expires, -1, "unchecked Remember Me must not persist a cookie");
    await page.reload();
    await page.waitForURL(at("/home"));
    await visible(page.getByRole("button", { name: /mounted-ui/i }));
    await page.getByRole("button", { name: /mounted-ui/i }).click();
    await page.getByText("Log out", { exact: true }).click();
    await page.waitForURL(at("/login"));
    assert.ok(!(await context.cookies()).some(value => value.name.startsWith("hs-sql-agent.browser.")),
      "logout left the transient refresh cookie behind");

    if (origin.startsWith("https:")) {
      stage = "actual browser SSO authorization and MFA challenge";
      const recovery = process.env.HSSQLAGENT_SMOKE_RECOVERY_CODE;
      assert.ok(recovery, "fixture recovery code required");
      const provider = new URL(origin);
      provider.hostname = "localhost";
      provider.pathname = "/test-only/oidc/authorize";
      await page.getByLabel("Remember me", { exact: true }).check();
      await page.getByRole("button", { name: "Sign in with SSO" }).click();
      await page.waitForURL(url => url.origin === provider.origin && url.pathname === provider.pathname);
      const query = new URL(page.url()).searchParams;
      assert.equal(query.get("redirect_uri"), at("/api/auth/oidc/signin"));
      assert.equal(query.get("code_challenge_method"), "S256");
      assert.ok(query.get("nonce") && query.get("state") && query.get("code_challenge"));
      const sso = page.waitForResponse(response =>
        new URL(response.url()).origin === origin &&
        new URL(response.url()).pathname === prefix + "/api/auth/browser/oidc/exchange");
      await page.getByRole("button", { name: "Continue", exact: true }).click();
      const exchanged = await sso;
      assert.equal(exchanged.status(), 200);
      const ssoBody = await exchanged.json();
      assert.equal(ssoBody.requiresMfa, true);
      assert.ok(!["accessToken", "refreshToken", "mfaToken"].some(key => key in ssoBody));
      await page.waitForURL(at("/mfa"));
      const challenge = (await context.cookies()).find(value => value.name.startsWith("hs-sql-agent.mfa."));
      assert.ok(challenge?.httpOnly && challenge.secure && challenge.sameSite === "Strict");
      assert.equal(challenge.path, prefix + "/api/auth/browser");
      assert.ok(!(await context.cookies()).some(value => value.name.startsWith("hs-sql-agent.browser.")));
      const preMfa = await page.evaluate(async path =>
        (await fetch(path, { headers: { "X-HsSqlAgent-Ui": "1" } })).status,
        prefix + "/api/auth/browser/session");
      assert.equal(preMfa, 401, "challenge cookie granted full session");
      assert.deepEqual(await authKeys(), []);
      assert.ok(!(await page.evaluate(() => Object.keys(sessionStorage))).some(key => key.endsWith("ssoRememberMe")));

      stage = "browser MFA failure then success and least privilege";
      const verifyResponse = () => page.waitForResponse(response =>
        new URL(response.url()).pathname === prefix + "/api/auth/browser/mfa/verify");
      await page.getByLabel("Verification code").fill("invalid-code");
      const invalid = verifyResponse();
      await page.getByRole("button", { name: "Verify" }).click();
      assert.equal((await invalid).status(), 401);
      await page.getByLabel("Verification code").fill(recovery);
      const valid = verifyResponse();
      const mfaRefresh = page.waitForResponse(response =>
        new URL(response.url()).pathname === prefix + "/api/auth/browser/refresh" &&
        response.request().method() === "POST");
      await page.getByRole("button", { name: "Verify" }).click();
      const verified = await valid;
      assert.equal(verified.status(), 200);
      const identity = await verified.json();
      assert.equal(identity.email, "external-mounted@example.test");
      assert.equal(identity.permissions.length, 0);
      assert.ok(!["accessToken", "refreshToken", "mfaToken"].some(key => key in identity));
      await page.waitForURL(at("/403"));
      const remembered = (await context.cookies()).find(value => value.name.startsWith("hs-sql-agent.browser."));
      assert.ok(remembered?.httpOnly && remembered.secure && remembered.expires > Date.now() / 1000);
      assert.ok(!(await context.cookies()).some(value => value.name.startsWith("hs-sql-agent.mfa.")));
      assert.deepEqual(await authKeys(), []);
      const refreshed = await mfaRefresh;
      assert.equal(refreshed.status(), 200);
      const { accessToken } = await refreshed.json();
      assert.ok(typeof accessToken === "string" && accessToken.length > 0);
      const denial = await page.evaluate(async ({ path, token }) => {
        const response = await fetch(path, {
          headers: { "X-HsSqlAgent-Ui": "1", Authorization: "Bearer " + token },
        });
        return { status: response.status, code: (await response.json()).code };
      }, { path: dbApi, token: accessToken });
      assert.equal(denial.status, 403, "unmapped SSO identity must be authenticated but not authorized");
      assert.equal(denial.code, "permission_denied");
    }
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
    const provider = page.getByRole("combobox", { name: "SQL Provider", exact: true });
    const tls = page.getByRole("combobox", { name: "TLS transport", exact: true });
    // New network connections must offer the verified default. Exercise the
    // explicit legacy choice before continuing the existing SQLite mutation.
    await visible(tls);
    assert.match(await tls.innerText(), /VerifyFull/);
    await tls.click();
    await page.getByRole("option", { name: "Driver default — legacy compatibility", exact: true }).click();
    await visible(page.getByText("TLS and server identity verification are not guaranteed.", { exact: false }));
    await provider.click();
    await page.getByRole("option", { name: "Oracle", exact: true }).click();
    await tls.waitFor({ state: "hidden" });
    const oracleTransport = page.getByRole("combobox", { name: "Oracle transport", exact: true });
    await visible(oracleTransport);
    assert.match(await oracleTransport.innerText(), /TCPS/);
    await provider.click();
    await page.getByRole("option", { name: "Firebird", exact: true }).click();
    await oracleTransport.waitFor({ state: "hidden" });
    const firebirdTransport = page.getByRole("combobox", { name: "Firebird wire encryption", exact: true });
    await visible(firebirdTransport);
    assert.match(await firebirdTransport.innerText(), /Required/);
    await page.getByRole("combobox", { name: "SQL Provider", exact: true }).click();
    await page.getByRole("option", { name: "SQLite", exact: true }).click();
    await firebirdTransport.waitFor({ state: "hidden" });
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
  stage = "enforced CSP rejects unapproved inline script";
  assert.deepEqual(cspViolations, [], "ordinary Admin UI navigation violated its CSP");
  const blocked = await page.evaluate(() => new Promise(resolve => {
    const script = document.createElement("script");
    script.textContent = "document.documentElement.dataset.cspProbe = 'executed'";
    const timer = setTimeout(() => resolve(false), 3000);
    document.addEventListener("securitypolicyviolation", event => {
      if (event.disposition === "enforce" && event.effectiveDirective.startsWith("script-src") &&
          event.blockedURI === "inline") {
        clearTimeout(timer);
        resolve(!document.documentElement.dataset.cspProbe);
      }
    });
    document.body.appendChild(script);
  }));
  assert.equal(blocked, true, "unapproved inline script was not blocked by CSP");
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
  throw new Error(safeError(error?.message ?? error));
} finally {
  await browser.close();
}
