import { hasPermissionKey } from "@/lib/permissions"
import { useAuthStore } from "@/stores/auth"
import { hostEntryRoute, hostSessionMode } from "@/lib/hostAdminSession"

export default defineNuxtRouteMiddleware(async (to, _from) => {
  if (import.meta.server) return;

  const publicRoutes = ["/login", "/sign-up", "/forgot-password", "/reset-password", "/sso-callback", "/mfa", "/403"];
  const auth = useAuthStore();
  if (hostSessionMode) {
    if (to.path === "/403") return;
    return auth.loadHostSession().then(available => {
      if (!available) return navigateTo("/403");
      if (to.path === "/" || publicRoutes.includes(to.path) || to.path === "/account" || to.path.startsWith("/auth/")) {
        return navigateTo(hostEntryRoute(auth.permissions));
      }
      const required = to.meta.permission;
      if (typeof required !== "string" || !hasPermissionKey(auth.permissions, required)) return navigateTo("/403");
    });
  }
  if (to.path === "/mfa" || to.path === "/sso-callback" ||
      to.path === "/forgot-password" || to.path === "/reset-password" || to.path === "/403") return;
  let authenticated: boolean;
  try {
    authenticated = auth.initialized ? auth.isAuthenticated : await auth.restore();
  } catch {
    throw createError({
      statusCode: 503,
      statusMessage: "Unable to verify your session. Reload the page to try again.",
      fatal: true,
    });
  }
  if (!authenticated) {
    if (!publicRoutes.includes(to.path)) return navigateTo("/login");
    return;
  }

  if (auth.requiresPasswordChange || auth.requiresMfaEnrollment) {
    if (to.path !== "/account") return navigateTo("/account");
  }
  if (to.path === "/" || to.path === "/login" || to.path === "/sign-up") {
    return navigateTo("/home");
  }

  const required = to.meta.permission as string | undefined;
  if (required && !hasPermissionKey(auth.permissions, required)) {
    return navigateTo("/403");
  }
});
