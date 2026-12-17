import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { createPinia, setActivePinia } from "pinia";
import { refreshBrowserSession } from "@/api/auth";
import { useAuthStore } from "@/stores/auth";

vi.mock("@/api/auth", () => ({
  refreshBrowserSession: vi.fn(), exchangeOidcCode: vi.fn(), signIn: vi.fn(),
  signOut: vi.fn(), signUp: vi.fn(), verifyMfa: vi.fn(),
}));

type TestRoute = { path: string; meta: { permission?: string } };
type RouteMiddleware = (to: TestRoute, from: TestRoute) => unknown;
const navigate = vi.fn((path: string) => path);
let middleware: RouteMiddleware;
const session = {
  accessToken: "short-lived-access",
  userId: 42,
  sessionId: "session-42",
  userName: "Operator", email: "operator@example.com", roles: ["Operator"],
  requiresMfa: false, requiresPasswordChange: false, requiresMfaEnrollment: false,
  permissions: [{ permissionId: 1, name: "Role Management", path: "/auth/role",
    actions: [{ actionId: 1, code: "view", name: "View" }] }],
};
const route = (path: string, permission?: string): TestRoute => ({
  path, meta: permission ? { permission } : {},
});
const visit = async (path: string, permission?: string) =>
  await middleware(route(path, permission), route("/previous"));

beforeAll(async () => {
  vi.stubGlobal("defineNuxtRouteMiddleware", (handler: RouteMiddleware) => handler);
  vi.stubGlobal("navigateTo", navigate);
  vi.stubGlobal("createError", (options: { statusMessage: string }) => new Error(options.statusMessage));
  middleware = (await import("./auth.global")).default as unknown as RouteMiddleware;
});
beforeEach(() => {
  localStorage.clear();
  setActivePinia(createPinia());
  navigate.mockClear();
  vi.resetAllMocks();
  vi.mocked(refreshBrowserSession).mockRejectedValue({ response: { status: 401, data: { code: "refresh_token_invalid" } } });
});
afterEach(() => useAuthStore().$dispose());
afterAll(() => vi.unstubAllGlobals());

describe("production Cookie route middleware", () => {
  it("denies a protected route even when obsolete local JWTs remain", async () => {
    localStorage.setItem("accessToken", "legacy");
    expect(await visit("/runtime/db-management")).toBe("/login");
    expect(localStorage.getItem("accessToken")).toBeNull();
  });
  it("reports a failed session request instead of redirecting a protected deep link to login", async () => {
    vi.mocked(refreshBrowserSession).mockRejectedValueOnce({ response: { status: 503 } });
    await expect(visit("/runtime/db-management")).rejects.toThrow("Unable to verify your session");
    expect(navigate).not.toHaveBeenCalled();
    expect(useAuthStore().isAuthenticated).toBe(false);
  });
  it("leaves MFA and SSO callback routes reachable without a browser session", async () => {
    expect(await visit("/mfa")).toBeUndefined();
    expect(await visit("/sso-callback")).toBeUndefined();
    expect(navigate).not.toHaveBeenCalled();
  });
  it("restores authenticated deep links and redirects the login route to home", async () => {
    vi.mocked(refreshBrowserSession).mockResolvedValue(session);
    expect(await visit("/auth/role", "/auth/role.view")).toBeUndefined();
    expect(await visit("/login")).toBe("/home");
  });
  it.each(["requiresPasswordChange", "requiresMfaEnrollment"] as const)(
    "honors required account setup: %s", async flag => {
      vi.mocked(refreshBrowserSession).mockResolvedValue({ ...session, [flag]: true });
      expect(await visit("/home")).toBe("/account");
      expect(await visit("/account")).toBeUndefined();
    },
  );
  it("rejects a missing canonical grant despite successful cookie authentication", async () => {
    vi.mocked(refreshBrowserSession).mockResolvedValue(session);
    expect(await visit("/auth/role", "/auth/role.delete")).toBe("/403");
  });
});
