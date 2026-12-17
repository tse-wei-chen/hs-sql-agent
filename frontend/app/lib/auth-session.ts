import { ref } from "vue"
import { mountStorageKey } from "./mountPath"

// Short-lived access credential lives only in this JS realm. No web storage,
 // cookie, persisted Pinia state or cross-tab token messages.
let accessToken: string | null = null
export function getAccessToken() { return accessToken }
export function setAccessToken(value: string | null) { accessToken = value }

// An invalidation signal, never a persisted credential.
export const authSessionRevision = ref(0)
export function invalidateAuthSession() { authSessionRevision.value += 1 }

// Local request ordering only; never transmitted or persisted.
let authRequestEpoch = 0
export function getAuthRequestEpoch() { return authRequestEpoch }
export function advanceAuthRequestEpoch() { authRequestEpoch += 1 }

export function clearLegacyAuthStorage() {
  if (typeof window === "undefined") return
  for (const storageName of ["localStorage", "sessionStorage"] as const) {
    try {
      const storage = window[storageName]
      for (const key of ["accessToken", "refreshToken", "permissions", "userEmail", "userName", "mfaToken"])
        storage.removeItem(mountStorageKey(key))
    } catch { /* Browser may disable access to storage. */ }
  }
}
