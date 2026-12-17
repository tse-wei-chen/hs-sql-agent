import { afterEach, beforeEach, describe, expect, it, vi } from "vitest"
import { createPinia, setActivePinia } from "pinia"
import { useAuthStore } from "@/stores/auth"
import { refreshBrowserSession } from "@/api/auth"
import { getAccessToken, authSessionRevision, advanceAuthRequestEpoch } from "@/lib/auth-session"

vi.mock("@/api/auth", () => ({
  refreshBrowserSession: vi.fn(), exchangeOidcCode: vi.fn(), signIn: vi.fn(),
  signOut: vi.fn(), signUp: vi.fn(), verifyMfa: vi.fn(),
}))
vi.mock("vue-sonner", () => ({ toast: { error: vi.fn() } }))
import { xiorInstanceSession } from "./xiorInstance"

describe("session-scoped HTTP responses", () => {
  it.each([200, 401, 403])("rejects stale HTTP %i without invalidating the current identity", async status => {
    let resolve!: (response: Response) => void
    let started!: () => void
    const dispatched = new Promise<void>(done => { started = done })
    const revision = authSessionRevision.value
    const pending = xiorInstanceSession.get("/probe", {
      fetch: () => new Promise<Response>(done => { resolve = done; started() }),
    })
    const result = expect(pending).rejects.toThrow("Session changed while request was in flight")
    await dispatched
    advanceAuthRequestEpoch()
    resolve(new Response("{}", { status, headers: { "Content-Type": "application/json" } }))
    await result
    expect(authSessionRevision.value).toBe(revision)
  })
})

describe("browser access renewal", () => {
  const session = {
    userId: 42, sessionId: "same-session", userName: "Operator", email: "operator@example.test",
    permissions: [], requiresMfa: false, requiresPasswordChange: false, requiresMfaEnrollment: false,
  }
  let auth: ReturnType<typeof useAuthStore>
  const failure = (status: number, code: string) =>
    new Response(JSON.stringify({ code }), { status, headers: { "Content-Type": "application/problem+json" } })
  beforeEach(async () => {
    vi.resetAllMocks()
    setActivePinia(createPinia())
    auth = useAuthStore()
    vi.mocked(refreshBrowserSession).mockResolvedValueOnce({ ...session, accessToken: "old-token" })
    expect(await auth.restore()).toBe(true)
    vi.mocked(refreshBrowserSession).mockClear()
    vi.mocked(refreshBrowserSession).mockResolvedValue({ ...session, accessToken: "new-token" })
  })
  afterEach(() => { auth.clear(); auth.$dispose() })

  it("coalesces concurrent access-expired reads and retries each once with the renewed token", async () => {
    const fetch = vi.fn(async (_url, init) =>
      new Headers(init?.headers).get("Authorization") === "Bearer old-token"
        ? failure(401, "access_token_expired")
        : new Response("{}", { status: 200 }))
    await Promise.all([
      xiorInstanceSession.get("/one", { fetch }),
      xiorInstanceSession.get("/two", { fetch }),
    ])
    expect(fetch).toHaveBeenCalledTimes(4)
    expect(refreshBrowserSession).toHaveBeenCalledTimes(1)
    expect(getAccessToken()).toBe("new-token")
  })

  it("never loops when the renewed token is also rejected", async () => {
    const fetch = vi.fn(async () => failure(401, "access_token_expired"))
    await expect(xiorInstanceSession.get("/always-expired", { fetch })).rejects.toThrow()
    expect(fetch).toHaveBeenCalledTimes(2)
    expect(refreshBrowserSession).toHaveBeenCalledTimes(1)
  })

  it("does not treat an unclassified business 401 as refresh rejection", async () => {
    const fetch = vi.fn(async () => failure(401, "unknown"))
    await expect(xiorInstanceSession.get("/unknown", { fetch })).rejects.toThrow()
    expect(refreshBrowserSession).not.toHaveBeenCalled()
    expect(auth.isAuthenticated).toBe(true)
  })

  it("does not refresh or sign out on a permission denial", async () => {
    const fetch = vi.fn(async () => failure(403, "permission_denied"))
    await expect(xiorInstanceSession.get("/denied", { fetch })).rejects.toThrow()
    expect(refreshBrowserSession).not.toHaveBeenCalled()
    expect(auth.isAuthenticated).toBe(true)
  })

  it("renews after a mutation's access failure without replaying the mutation", async () => {
    const fetch = vi.fn(async () => failure(401, "access_token_expired"))
    await expect(xiorInstanceSession.post("/mutation", {}, { fetch })).rejects.toThrow()
    expect(fetch).toHaveBeenCalledTimes(1)
    expect(refreshBrowserSession).toHaveBeenCalledTimes(1)
    expect(getAccessToken()).toBe("new-token")
  })
})
