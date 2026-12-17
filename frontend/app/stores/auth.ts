import { onScopeDispose, ref, watch } from "vue"
import { defineStore } from "pinia"
import {
  exchangeOidcCode, refreshBrowserSession,
  signIn as requestSignIn, signOut as requestSignOut,
  signUp as requestSignUp, verifyMfa as requestVerifyMfa,
} from "@/api/auth"
import { advanceAuthRequestEpoch, authSessionRevision, clearLegacyAuthStorage, setAccessToken } from "@/lib/auth-session"
import { mountedPath } from "@/lib/mountPath"
import { fetchHostSession, hostSessionMode } from "@/lib/hostAdminSession"
import type { PermissionGrant } from "@/lib/permissions"

export type SignInOutcome = "authenticated" | "mfa" | "invalid"
type BrowserSession = {
  userName: string
  email: string
  userId?: number
  sessionId?: string
  permissions: PermissionGrant[]
  requiresMfa: false
  requiresPasswordChange: boolean
  requiresMfaEnrollment: boolean
}

function isBrowserSession(value: unknown): value is BrowserSession & { accessToken?: string } {
  if (!value || typeof value !== "object") return false
  const session = value as Record<string, unknown>
  return typeof session.userName === "string" && typeof session.email === "string"
    && session.requiresMfa === false
    && typeof session.requiresPasswordChange === "boolean"
    && typeof session.requiresMfaEnrollment === "boolean"
    && Array.isArray(session.permissions)
    && session.permissions.every(grant =>
      grant && typeof grant.path === "string" && Array.isArray(grant.actions)
      && grant.actions.every((action: unknown) =>
        action && typeof action === "object" && typeof (action as { code?: unknown }).code === "string"))
    && (!("accessToken" in session) || (typeof session.accessToken === "string" && session.accessToken.length > 0))
    && !("refreshToken" in session) && !("mfaToken" in session)
}

export const useAuthStore = defineStore("auth", () => {
  const isAuthenticated = ref(false)
  const refreshRejected = ref(false)
  const permissions = ref<PermissionGrant[]>([])
  const userName = ref("")
  const userEmail = ref("")
  const userId = ref<number | null>(null)
  const requiresPasswordChange = ref(false)
  const requiresMfaEnrollment = ref(false)
  let identitySessionId: string | null = null
  setAccessToken(null)
  let generation = 0
  let restoring: Promise<boolean> | null = null
  let mutating = false
  clearLegacyAuthStorage()

  function fence(advanceEpoch = true) {
    generation++
    restoring = null
    if (advanceEpoch) advanceAuthRequestEpoch()
  }

  function reset(advanceEpoch = true) {
    fence(advanceEpoch)
    isAuthenticated.value = false
    refreshRejected.value = false
    setAccessToken(null)
    userId.value = null
    identitySessionId = null
    permissions.value = []
    userName.value = ""
    userEmail.value = ""
    requiresPasswordChange.value = false
    requiresMfaEnrollment.value = false
  }

  const channel = !hostSessionMode && typeof window !== "undefined" && typeof BroadcastChannel !== "undefined"
    ? new BroadcastChannel("hs-sql-agent:session:" + mountedPath("/")) : null
  if (channel) {
    channel.onmessage = () => {
      reset()
      window.location.reload()
    }
    onScopeDispose(() => channel.close())
  }

  function clear() {
    reset()
    clearLegacyAuthStorage()
    channel?.postMessage("changed")
  }
  // A 401 may be produced by a stale request in another tab. Do not broadcast
  // it recursively; explicit identity changes/logout do broadcast.
  watch(authSessionRevision, () => reset(), { flush: "sync" })

  function apply(session: BrowserSession & { accessToken: string }) {
    setAccessToken(session.accessToken)
    userId.value = typeof session.userId === "number" ? session.userId : null
    identitySessionId = session.sessionId ?? null
    permissions.value = session.permissions
    userName.value = session.userName
    userEmail.value = session.email
    requiresPasswordChange.value = session.requiresPasswordChange
    requiresMfaEnrollment.value = session.requiresMfaEnrollment
    isAuthenticated.value = true
    refreshRejected.value = false
  }

  async function loadHostSession() {
    // Host-owned session projections run on navigation; they do not themselves
    // change the browser cookie or invalidate unrelated in-flight requests.
    reset(false)
    const version = generation
    try {
      const session = await fetchHostSession()
      if (version !== generation) return false
      permissions.value = session.permissions
      userName.value = session.userName
      isAuthenticated.value = true
      return true
    } catch { return false }
  }

  // All cookie-mutating requests share a mount-scoped Web Lock across tabs.
  // The backend still enforces rotation/revocation if Web Locks are unavailable.
  async function withBrowserLock<T>(operation: () => Promise<T>): Promise<T> {
    if (typeof navigator !== "undefined" && navigator.locks)
      return navigator.locks.request("hs-sql-agent:refresh:" + mountedPath("/"), operation)
    return operation()
  }

  function restore(): Promise<boolean> {
    if (mutating) return Promise.resolve(false)
    if (restoring) return restoring
    const version = generation
    const previousIdentity = identitySessionId
    const pending = (async () => {
      try {
        const session = await withBrowserLock(() => {
          if (version !== generation) return Promise.resolve(null)
          return refreshBrowserSession()
        })
        if (version !== generation) return false
        if (!isBrowserSession(session) || !session.accessToken || typeof session.userId !== "number" ||
            typeof session.sessionId !== "string" || !session.sessionId) throw new Error("Invalid browser session response.")
        if (previousIdentity !== null && session.sessionId !== previousIdentity)
          throw new Error("Browser identity changed during refresh.")
        apply({ ...session, accessToken: session.accessToken })
        return true
      } catch (error: unknown) {
        if (version !== generation) return false
        reset()
        // A transport failure or server error is not proof of logout.
        // Keep authorization fail-closed, but let navigation report the failure.
        const response = (error as { response?: { status?: number; data?: { code?: string } } } | null)?.response
        if (response?.status === 401 && response.data?.code === "refresh_token_invalid") {
          refreshRejected.value = true
          return false
        }
        throw error
      }
    })()
    restoring = pending
    const finish = () => { if (restoring === pending) restoring = null }
    void pending.then(finish, finish)
    return pending
  }

  async function complete(response: unknown, version: number): Promise<SignInOutcome> {
    if (isBrowserSession(response)) {
      // Credential entry points set the HttpOnly refresh cookie. Exchange it
      // before publishing authenticated state; no access token is persisted.
      let session: unknown
      try { session = await refreshBrowserSession() }
      catch (error) { if (version === generation) reset(); throw error }
      if (version !== generation) return "invalid"
      if (!isBrowserSession(session) || !session.accessToken || typeof session.userId !== "number" ||
          typeof session.sessionId !== "string" || !session.sessionId) { reset(); return "invalid" }
      reset()
      apply({ ...session, accessToken: session.accessToken })
      channel?.postMessage("changed")
      return "authenticated"
    }
    reset()
    if (response && typeof response === "object" && "requiresMfa" in response
      && response.requiresMfa === true && !("mfaToken" in response)) {
      channel?.postMessage("changed")
      return "mfa"
    }
    return "invalid"
  }

  function beginMutation() {
    if (mutating) throw new Error("Authentication operation already in progress.")
    mutating = true
    refreshRejected.value = false
    fence()
    return generation
  }

  async function authenticate(request: () => Promise<unknown>): Promise<SignInOutcome> {
    const version = beginMutation()
    try {
      return await withBrowserLock(async () => {
        if (version !== generation) return "invalid"
        const response = await request()
        if (version !== generation) return "invalid"
        return complete(response, version)
      })
    } finally { mutating = false }
  }

  async function login(email: string, password: string, rememberMe = false): Promise<SignInOutcome> {
    return authenticate(() => requestSignIn(email.trim(), password, rememberMe))
  }
  async function register(email: string, password: string): Promise<boolean> {
    return await authenticate(() => requestSignUp(email.trim(), password)) === "authenticated"
  }
  async function completeMfa(code: string): Promise<void> {
    if (await authenticate(() => requestVerifyMfa(code)) !== "authenticated")
      throw new Error("MFA verification returned no session.")
  }
  async function completeSso(code: string, rememberMe = false): Promise<SignInOutcome> {
    return authenticate(() => exchangeOidcCode(code, rememberMe))
  }
  async function logout() {
    const version = beginMutation()
    try {
      await withBrowserLock(async () => {
        if (version !== generation) throw new Error("Session changed during sign-out.")
        await requestSignOut()
        if (version !== generation) throw new Error("Session changed during sign-out.")
        clear()
      })
    } finally { mutating = false }
  }
  return {
    permissions, userName, userEmail, userId, requiresPasswordChange, requiresMfaEnrollment,
    isAuthenticated, refreshRejected, restore, clear, loadHostSession,
    login, register, completeMfa, completeSso, logout,
  }
})
