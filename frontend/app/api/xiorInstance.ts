import xior from "xior";
import { mountedPath } from "@/lib/mountPath";
import { hostSessionMode } from "@/lib/hostAdminSession";
import { invalidateAuthSession } from "@/lib/auth-session";
import { toast } from "vue-sonner";

const options = {
  baseURL: mountedPath("/api"),
  timeout: 10000,
  headers: { "X-HsSqlAgent-Ui": "1" },
};

// Both clients use same-origin browser cookies. No token refresh or automatic
// replay of a failed mutation. Keep the existing protected-client import name.
export const xiorInstance = xior.create(options);
export const xiorInstanceToken = xior.create(options);
xiorInstanceToken.interceptors.response.use(
  response => response,
  (error: any) => {
    if (error.response?.status === 401) {
      invalidateAuthSession();
      const destination = mountedPath(hostSessionMode ? "/403" : "/login");
      if (window.location.pathname !== destination) window.location.replace(destination);
    } else if (error.response?.status === 403) {
      toast.error(hostSessionMode ? "Host permission denied." : "Permission denied.");
    }
    return Promise.reject(error);
  },
);
