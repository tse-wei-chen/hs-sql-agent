import { ref } from "vue"
import { mountStorageKey } from "./mountPath"

// Only an invalidation signal, never a credential store.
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
