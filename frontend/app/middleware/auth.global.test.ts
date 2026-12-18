import { afterAll, afterEach, beforeAll, beforeEach, describe, expect, it, vi } from "vitest";
import { createPinia, setActivePinia } from "pinia";
import { getBrowserSession, signIn } from "@/api/auth";
import { useAuthStore } from "@/stores/auth";

vi.mock("@/api/auth", () => ({
  getBrowserSession: vi.fn(), exchangeOidcCode: vi.fn(), signIn: vi.fn(),
  signOut: vi.fn(), signUp: vi.fn(), verifyMfa: vi.fn(),
}));

type TestRoute = { path: string; meta: { permission?: string } };
type RouteMiddleware = (to: TestRoute, from: TestRoute) => unknown;
const navigate = vi.fn((path: string) => path);
let middleware: RouteMiddleware;
const session = {
  userId: 42,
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
  vi.mocked(getBrowserSession).mockRejectedValue({ response: { status: 401 } });
});
afterEach(() => useAuthStore().$dispose());
afterAll(() => vi.unstubAllGlobals());

describe("production Cookie route middleware", () => {
  it("denies a protected route even when obsolete local JWTs remain", async () => {
    localStorage.setItem("accessToken", "legacy");
    expect(await visit("/runtime/db-management")).toBe("/login");
    expect(localStorage.getItem("accessToken")).toBeNull();
    expect(await visit("/login")).toBeUndefined();
    expect(getBrowserSession).toHaveBeenCalledTimes(1);
  });
  it("uses the sign-in projection through navigation and logout without another session request", async () => {
    const auth = useAuthStore();
    vi.mocked(signIn).mockResolvedValueOnce(session);
    await auth.login(session.email, "secret");
    expect(auth.roles).toEqual(session.roles);
    expect(await visit("/home")).toBeUndefined();
    expect(await visit("/auth/role", "/auth/role.view")).toBeUndefined();
    expect(await visit("/auth/role", "/auth/role.delete")).toBe("/403");
    await auth.logout();
    expect(auth.roles).toEqual([]);
    expect(await visit("/home")).toBe("/login");
    expect(getBrowserSession).not.toHaveBeenCalled();
  });
  it("reports a failed session request instead of redirecting a protected deep link to login", async () => {
    vi.mocked(getBrowserSession).mockRejectedValueOnce({ response: { status: 503 } });
    await expect(visit("/runtime/db-management")).rejects.toThrow("Unable to verify your session");
    expect(navigate).not.toHaveBeenCalled();
    expect(useAuthStore().isAuthenticated).toBe(false);
    expect(useAuthStore().initialized).toBe(false);
    vi.mocked(getBrowserSession).mockResolvedValueOnce(session);
    expect(await visit("/runtime/db-management")).toBeUndefined();
    expect(getBrowserSession).toHaveBeenCalledTimes(2);
  });
  it("leaves MFA and SSO callback routes reachable without a browser session", async () => {
    expect(await visit("/mfa")).toBeUndefined();
    expect(await visit("/sso-callback")).toBeUndefined();
    expect(navigate).not.toHaveBeenCalled();
  });
  it("restores authenticated deep links and redirects the login route to home", async () => {
    vi.mocked(getBrowserSession).mockResolvedValue(session);
    expect(await visit("/auth/role", "/auth/role.view")).toBeUndefined();
    expect(await visit("/login")).toBe("/home");
    expect(useAuthStore().roles).toEqual(session.roles);
    expect(getBrowserSession).toHaveBeenCalledTimes(1);
  });
  it.each(["requiresPasswordChange", "requiresMfaEnrollment"] as const)(
    "honors required account setup: %s", async flag => {
      vi.mocked(getBrowserSession).mockResolvedValue({ ...session, [flag]: true });
      expect(await visit("/home")).toBe("/account");
      expect(await visit("/account")).toBeUndefined();
    },
  );
  it("rejects a missing canonical grant despite successful cookie authentication", async () => {
    vi.mocked(getBrowserSession).mockResolvedValue(session);
    expect(await visit("/auth/role", "/auth/role.delete")).toBe("/403");
  });
});
