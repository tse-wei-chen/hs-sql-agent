import { ref } from "vue"
import { mountStorageKey } from "./mountPath"

export const authSessionRevision = ref(0)

export interface AuthSessionPayload {
  accessToken?: string | null
  refreshToken?: string | null
  permissions?: unknown
  email?: string | null
  userName?: string | null
}

// Single storage adapter for the Pinia projection, HTTP refresh interceptor and
// account-revocation paths. Never read auth storage directly in UI components.
export function readAuthSession(storage: Storage = localStorage) {
  return {
    accessToken: storage.getItem(mountStorageKey("accessToken")),
    refreshToken: storage.getItem(mountStorageKey("refreshToken")),
    permissions: storage.getItem(mountStorageKey("permissions")),
    email: storage.getItem(mountStorageKey("userEmail")),
    userName: storage.getItem(mountStorageKey("userName")),
  }
}

export function persistAuthSession(
  payload: AuthSessionPayload,
  storage: Storage = localStorage,
) {
  if (payload.accessToken) storage.setItem(mountStorageKey("accessToken"), payload.accessToken)
  if (payload.refreshToken) storage.setItem(mountStorageKey("refreshToken"), payload.refreshToken)
  if (Array.isArray(payload.permissions)) {
    storage.setItem(mountStorageKey("permissions"), JSON.stringify(payload.permissions))
  }
  if (payload.email) storage.setItem(mountStorageKey("userEmail"), payload.email)
  if (payload.userName) storage.setItem(mountStorageKey("userName"), payload.userName)
  authSessionRevision.value += 1
}

export function clearAuthSession(storage: Storage = localStorage) {
  storage.removeItem(mountStorageKey("accessToken"))
  storage.removeItem(mountStorageKey("refreshToken"))
  storage.removeItem(mountStorageKey("permissions"))
  storage.removeItem(mountStorageKey("userEmail"))
  storage.removeItem(mountStorageKey("userName"))
  authSessionRevision.value += 1
}
