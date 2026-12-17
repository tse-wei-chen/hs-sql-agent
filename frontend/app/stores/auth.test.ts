import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { createPinia, setActivePinia } from "pinia"
import { exchangeOidcCode, refreshBrowserSession, signIn, signOut, signUp, verifyMfa } from "@/api/auth"
import { useAuthStore } from "./auth"

vi.mock("@/api/auth", () => ({
  exchangeOidcCode: vi.fn(), refreshBrowserSession: vi.fn(), signIn: vi.fn(),
  signOut: vi.fn(), signUp: vi.fn(), verifyMfa: vi.fn(),
}))

const grants = [{
  permissionId: 1, name: "Role Management", path: "/auth/role",
  actions: [{ actionId: 1, code: "view", name: "View" }],
}]
const session = {
  accessToken: "short-lived-access",
  userId: 42,
  sessionId: "session-42",
  userName: "Operator", email: "operator@example.com", permissions: grants,
  roles: ["Operator"], requiresMfa: false, requiresPasswordChange: false,
  requiresMfaEnrollment: false,
}
let auth: ReturnType<typeof useAuthStore>

beforeEach(() => {
  localStorage.clear()
  sessionStorage.clear()
  vi.resetAllMocks()
  setActivePinia(createPinia())
  auth = useAuthStore()
  vi.mocked(refreshBrowserSession).mockResolvedValue(session)
})
afterEach(() => auth.$dispose())

describe("Browser Cookie session store", () => {
  it("restores identity and current grants from the server without persisting credentials", async () => {
    vi.mocked(refreshBrowserSession).mockResolvedValue({ ...session, requiresPasswordChange: true })
    expect(await auth.restore()).toBe(true)
    expect(auth.isAuthenticated).toBe(true)
    expect(auth.requiresPasswordChange).toBe(true)
    expect(auth.permissions).toEqual(grants)
    expect(localStorage.length + sessionStorage.length).toBe(0)
  })

  it("fails closed when the session endpoint rejects or returns malformed grants", async () => {
    vi.mocked(refreshBrowserSession).mockResolvedValueOnce(session)
    await auth.restore()
    vi.mocked(refreshBrowserSession).mockResolvedValueOnce({ ...session, permissions: [{}] })
    await expect(auth.restore()).rejects.toThrow("Invalid browser session response")
    expect(auth.permissions).toEqual([])
    vi.mocked(refreshBrowserSession).mockRejectedValueOnce({ response: { status: 401, data: { code: "refresh_token_invalid" } } })
    expect(await auth.restore()).toBe(false)
    expect(auth.isAuthenticated).toBe(false)
  })

  it("reports a temporary restore failure without granting access and allows a subsequent retry", async () => {
    vi.mocked(refreshBrowserSession).mockRejectedValueOnce(new Error("network unavailable")).mockResolvedValueOnce(session)
    await expect(auth.restore()).rejects.toThrow("network unavailable")
    expect(auth.isAuthenticated).toBe(false)
    expect(auth.permissions).toEqual([])
    expect(await auth.restore()).toBe(true)
  })

  it.each([401, 403, 503])("does not classify HTTP %i without the terminal refresh code as logout", async status => {
    const failure = { response: { status, data: { code: "unclassified_failure" } } }
    vi.mocked(refreshBrowserSession).mockRejectedValueOnce(failure)
    await expect(auth.restore()).rejects.toEqual(failure)
    expect(auth.refreshRejected).toBe(false)
    expect(auth.isAuthenticated).toBe(false)
  })

  it("rejects an unexpected identity change while renewing the current session", async () => {
    await auth.restore()
    vi.mocked(refreshBrowserSession).mockResolvedValueOnce({ ...session, sessionId: "different-session", userId: 99 })
    await expect(auth.restore()).rejects.toThrow("Browser identity changed during refresh")
    expect(auth.userId).toBeNull()
    expect(auth.permissions).toEqual([])
  })

  it("does not restore an in-flight session response after clearing the identity", async () => {
    let resolve!: (value: typeof session) => void
    vi.mocked(refreshBrowserSession).mockImplementation(() => new Promise(done => { resolve = done }))
    const pending = auth.restore()
    auth.clear()
    resolve(session)
    expect(await pending).toBe(false)
    expect(auth.isAuthenticated).toBe(false)
  })

  it("rejects overlapping identity mutations and does not restore during a pending sign-in", async () => {
    let resolve!: (value: typeof session) => void
    vi.mocked(signIn).mockImplementation(() => new Promise(done => { resolve = done }))
    const pending = auth.login("operator@example.com", "secret")
    await expect(auth.logout()).rejects.toThrow("Authentication operation already in progress")
    expect(signOut).not.toHaveBeenCalled()
    expect(await auth.restore()).toBe(false)
    expect(refreshBrowserSession).not.toHaveBeenCalled()
    resolve(session)
    expect(await pending).toBe("authenticated")
    expect(auth.userName).toBe("Operator")
  })

  it("does not apply an identity mutation that finishes after explicit invalidation", async () => {
    let resolve!: (value: typeof session) => void
    vi.mocked(signIn).mockImplementation(() => new Promise(done => { resolve = done }))
    const pending = auth.login("operator@example.com", "secret")
    auth.clear()
    resolve(session)
    expect(await pending).toBe("invalid")
    expect(auth.isAuthenticated).toBe(false)
    expect(auth.permissions).toEqual([])
  })

  it("signs in with explicit Remember Me and exchanges the refresh cookie", async () => {
    vi.mocked(signIn).mockResolvedValue(session)
    expect(await auth.login(" operator@example.com ", "secret", true)).toBe("authenticated")
    expect(signIn).toHaveBeenCalledWith("operator@example.com", "secret", true)
    expect(refreshBrowserSession).toHaveBeenCalledTimes(1)
    expect(auth.userName).toBe("Operator")
    expect(auth.permissions).toEqual(grants)
    expect(localStorage.length + sessionStorage.length).toBe(0)
  })

  it("rejects a malformed login or legacy token-only response", async () => {
    vi.mocked(signIn).mockResolvedValue({ accessToken: "legacy", refreshToken: "legacy" })
    expect(await auth.login("operator@example.com", "secret")).toBe("invalid")
    expect(auth.isAuthenticated).toBe(false)
    expect(auth.permissions).toEqual([])
  })

  it("clears previous grants for MFA and completes verification without a challenge token", async () => {
    vi.mocked(refreshBrowserSession).mockResolvedValue(session)
    await auth.restore()
    vi.mocked(signIn).mockResolvedValue({ requiresMfa: true })
    expect(await auth.login("another@example.com", "secret")).toBe("mfa")
    expect(auth.isAuthenticated).toBe(false)
    expect(auth.permissions).toEqual([])
    vi.mocked(verifyMfa).mockRejectedValueOnce(new Error("bad code")).mockResolvedValueOnce(session)
    await expect(auth.completeMfa("000000")).rejects.toThrow("bad code")
    await auth.completeMfa("123456")
    expect(verifyMfa).toHaveBeenLastCalledWith("123456")
    expect(auth.isAuthenticated).toBe(true)
    expect(sessionStorage.length).toBe(0)
  })

  it("registers and exchanges SSO through the same cookie refresh contract", async () => {
    vi.mocked(signUp).mockResolvedValue(session)
    expect(await auth.register("operator@example.com", "secret")).toBe(true)
    vi.mocked(exchangeOidcCode).mockResolvedValue({ requiresMfa: true })
    expect(await auth.completeSso("code")).toBe("mfa")
    expect(auth.isAuthenticated).toBe(false)
    expect(localStorage.length + sessionStorage.length).toBe(0)
  })

  it("does not report logout success on network failure and clears on confirmed logout", async () => {
    vi.mocked(refreshBrowserSession).mockResolvedValue(session)
    await auth.restore()
    vi.mocked(signOut).mockRejectedValueOnce(new Error("network unavailable")).mockResolvedValueOnce(undefined)
    await expect(auth.logout()).rejects.toThrow("network unavailable")
    expect(auth.isAuthenticated).toBe(true)
    await auth.logout()
    expect(auth.isAuthenticated).toBe(false)
    expect(auth.permissions).toEqual([])
  })
})
