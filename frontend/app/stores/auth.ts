import { onScopeDispose, ref, watch } from "vue"
import { defineStore } from "pinia"
import {
  exchangeOidcCode, getBrowserSession,
  signIn as requestSignIn, signOut as requestSignOut,
  signUp as requestSignUp, verifyMfa as requestVerifyMfa,
} from "@/api/auth"
import { advanceAuthRequestEpoch, authSessionRevision, clearLegacyAuthStorage } from "@/lib/auth-session"
import { mountedPath } from "@/lib/mountPath"
import { fetchHostSession, hostSessionMode } from "@/lib/hostAdminSession"
import type { PermissionGrant } from "@/lib/permissions"

export type SignInOutcome = "authenticated" | "mfa" | "invalid"
type BrowserSession = {
  userId?: number
  roles: string[]
  userName: string
  email: string
  permissions: PermissionGrant[]
  requiresMfa: false
  requiresPasswordChange: boolean
  requiresMfaEnrollment: boolean
}

function isBrowserSession(value: unknown): value is BrowserSession {
  if (!value || typeof value !== "object") return false
  const session = value as Record<string, unknown>
  return typeof session.userName === "string" && typeof session.email === "string"
    && (session.userId === undefined || Number.isSafeInteger(session.userId))
    && Array.isArray(session.roles) && session.roles.every(role => typeof role === "string")
    && session.requiresMfa === false
    && typeof session.requiresPasswordChange === "boolean"
    && typeof session.requiresMfaEnrollment === "boolean"
    && Array.isArray(session.permissions)
    && session.permissions.every(grant =>
      grant && typeof grant.path === "string" && Array.isArray(grant.actions)
      && grant.actions.every((action: unknown) =>
        action && typeof action === "object" && typeof (action as { code?: unknown }).code === "string"))
    && !("accessToken" in session) && !("refreshToken" in session) && !("mfaToken" in session)
}

export const useAuthStore = defineStore("auth", () => {
  const initialized = ref(false)
  const roles = ref<string[]>([])
  const isAuthenticated = ref(false)
  const permissions = ref<PermissionGrant[]>([])
  const userId = ref<number | null>(null)
  const userName = ref("")
  const userEmail = ref("")
  const requiresPasswordChange = ref(false)
  const requiresMfaEnrollment = ref(false)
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
    initialized.value = false
    roles.value = []
    isAuthenticated.value = false
    permissions.value = []
    userId.value = null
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
    initialized.value = true
    clearLegacyAuthStorage()
    channel?.postMessage("changed")
  }
  // A 401 may be produced by a stale request in another tab. Do not broadcast
  // it recursively; explicit identity changes/logout do broadcast.
  watch(authSessionRevision, () => reset(), { flush: "sync" })

  function apply(session: BrowserSession) {
    userId.value = session.userId ?? null
    roles.value = session.roles
    permissions.value = session.permissions
    userName.value = session.userName
    userEmail.value = session.email
    requiresPasswordChange.value = session.requiresPasswordChange
    requiresMfaEnrollment.value = session.requiresMfaEnrollment
    isAuthenticated.value = true
    initialized.value = true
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

  function restore(): Promise<boolean> {
    if (mutating) return Promise.resolve(false)
    if (restoring) return restoring
    const version = generation
    const pending = (async () => {
      try {
        const session = await getBrowserSession()
        if (version !== generation) return false
        if (!isBrowserSession(session)) throw new Error("Invalid session response.")
        apply(session)
        return true
      } catch (error) {
        if (version !== generation) return false
        reset()
        if ((error as { response?: { status?: number } })?.response?.status === 401) {
          // A confirmed anonymous session also completes startup (including /login redirects).
          initialized.value = true
          return false
        }
        throw error
      }
    })()
    restoring = pending
    const release = () => { if (restoring === pending) restoring = null }
    void pending.then(release, release)
    return pending
  }

  function complete(response: unknown): SignInOutcome {
    reset()
    if (isBrowserSession(response)) {
      apply(response)
      channel?.postMessage("changed")
      return "authenticated"
    }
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
    fence()
    return generation
  }

  async function authenticate(request: () => Promise<unknown>): Promise<SignInOutcome> {
    const version = beginMutation()
    try {
      const response = await request()
      if (version !== generation) return "invalid"
      return complete(response)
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
      await requestSignOut()
      if (version !== generation) throw new Error("Session changed during sign-out.")
      clear()
    } finally { mutating = false }
  }
  return {
    initialized, roles, permissions, userId, userName, userEmail, requiresPasswordChange, requiresMfaEnrollment,
    isAuthenticated, restore, clear, loadHostSession,
    login, register, completeMfa, completeSso, logout,
  }
})
