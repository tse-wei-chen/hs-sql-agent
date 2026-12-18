import xior from "xior";
import { mountedPath } from "@/lib/mountPath";
import { hostSessionMode } from "@/lib/hostAdminSession";
import { getAuthRequestEpoch, invalidateAuthSession } from "@/lib/auth-session";
import { toast } from "vue-sonner";

const options = {
  baseURL: mountedPath("/api"),
  timeout: 10000,
  credentials: "same-origin" as const,
  headers: { "X-HsSqlAgent-Ui": "1" },
};

// Both clients use same-origin browser cookies. No token refresh or automatic
// replay of a failed mutation.
export const xiorInstance = xior.create(options);
export const xiorInstanceSession = xior.create(options);
// Xior 0.8 returns the same request config in the response/error. Keep the
// epoch in a WeakMap rather than putting internal metadata on the wire.
const requestEpochs = new WeakMap<object, number>();
xiorInstanceSession.interceptors.request.use(config => {
  requestEpochs.set(config, getAuthRequestEpoch());
  return config;
});
xiorInstanceSession.interceptors.response.use(
  response => {
    if (requestEpochs.get(response.config) !== getAuthRequestEpoch())
      throw new Error("Session changed while request was in flight.");
    return response;
  },
  (error: any) => {
    if (error.response && requestEpochs.get(error.response.config) !== getAuthRequestEpoch())
      return Promise.reject(new Error("Session changed while request was in flight."));
    if (error.response?.status === 401) {
      invalidateAuthSession();
      const destination = mountedPath(hostSessionMode ? "/403" : "/login");
      if (window.location.pathname !== destination) window.location.replace(destination);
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
