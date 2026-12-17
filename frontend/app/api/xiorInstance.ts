import xior from "xior";
import { mountedPath } from "@/lib/mountPath";
import { hostSessionMode } from "@/lib/hostAdminSession";
import { getAccessToken, getAuthRequestEpoch, invalidateAuthSession } from "@/lib/auth-session";
import { toast } from "vue-sonner";
import { useAuthStore } from "@/stores/auth";

const options = {
  baseURL: mountedPath("/api"),
  timeout: 10000,
  credentials: "same-origin" as const,
  headers: { "X-HsSqlAgent-Ui": "1" },
};

// Only auth endpoints receive the refresh cookie (server-scoped path).
// Business requests use the short-lived memory access credential.
export const xiorInstance = xior.create(options);
export const xiorInstanceSession = xior.create(options);
// Xior 0.8 returns the same request config in the response/error. Keep the
// epoch in a WeakMap rather than putting internal metadata on the wire.
const requestEpochs = new WeakMap<object, { epoch: number; token: string | null }>();
const retries = new WeakSet<object>();
xiorInstanceSession.interceptors.request.use(config => {
  const token = hostSessionMode ? null : getAccessToken();
  requestEpochs.set(config, { epoch: getAuthRequestEpoch(), token });
  if ((config as typeof config & { __hsaRetry?: boolean }).__hsaRetry) retries.add(config);
  if (token) config.headers = { ...config.headers, Authorization: "Bearer " + token };
  return config;
});
xiorInstanceSession.interceptors.response.use(
  response => {
    if (requestEpochs.get(response.config)?.epoch !== getAuthRequestEpoch())
      throw new Error("Session changed while request was in flight.");
    return response;
  },
  async (error: any) => {
    if (error.response && requestEpochs.get(error.response.config)?.epoch !== getAuthRequestEpoch())
      return Promise.reject(new Error("Session changed while request was in flight."));
    if (error.response?.status === 401) {
      if (hostSessionMode) {
        invalidateAuthSession();
        const destination = mountedPath("/403");
        if (window.location.pathname !== destination) window.location.replace(destination);
        throw error;
      }
      const config = error.response.config;
      const original = requestEpochs.get(config);
      const code = error.response.data?.code;
      if (!original || retries.has(config) || !["access_token_expired", "access_token_invalid", "access_token_missing",
          "session_revoked", "session_expired", "session_invalid", "permissions_changed", "account_disabled"].includes(code))
        throw error;
      const auth = useAuthStore();
      if (original.token === getAccessToken()) {
        const restored = await auth.restore();
        if (!restored) {
          if (auth.refreshRejected) {
            const destination = mountedPath("/login");
            if (window.location.pathname !== destination) window.location.replace(destination);
          }
          throw error;
        }
      }
      if (original.epoch !== getAuthRequestEpoch() || !getAccessToken()) throw error;
      // Never automatically replay a mutation. Only a read rejected before
      // controller execution by the JWT challenge is eligible for a single retry.
      if (["GET", "HEAD"].includes(String(config.method ?? "GET").toUpperCase()) &&
          ["access_token_expired", "access_token_invalid", "access_token_missing"].includes(code)) {
        // Xior merges a fresh config; carry the retry marker through its request interceptor.
        return xiorInstanceSession.request({ ...config, headers: { ...config.headers }, __hsaRetry: true } as typeof config);
      }
      throw error;
    } else if (error.response?.status === 403) {
      const code = error.response.data?.code;
      if (!hostSessionMode && ["password_change_required", "mfa_enrollment_required"].includes(code)) {
        const destination = mountedPath("/account");
        if (window.location.pathname !== destination) window.location.replace(destination);
      } else toast.error(hostSessionMode ? "Host permission denied." : "Permission denied.");
    }
    return Promise.reject(error);
  },
);
