import { buildAdminNavigation } from "./adminNavigation";
import { hasPermissionKey, parsePermissionKey, Permissions, type PermissionGrant } from "./permissions";
import { mountedPath } from "./mountPath";

export const hostSessionMode = typeof document !== "undefined" &&
  document.querySelector<HTMLMetaElement>('meta[name="hs-sql-agent-auth"]')?.content === "host";

const allowed = new Set<string>([
  Permissions.Home.View,
  ...Object.values(Permissions.Runtime.McpKeys),
  ...Object.values(Permissions.Runtime.CustomTools),
  ...Object.values(Permissions.Runtime.DbManagement).filter(key => typeof key === "string"),
  ...Object.values(Permissions.Runtime.DbManagement.Semantic),
  ...Object.values(Permissions.Runtime.Audit),
  ...Object.values(Permissions.Runtime.Security),
  ...Object.values(Permissions.Runtime.Operability),
]);

export function projectHostPermissions(value: unknown): PermissionGrant[] {
  if (!Array.isArray(value)) throw new Error("Invalid host session permissions.");
  const grants = new Map<string, PermissionGrant>();
  for (const key of value) {
    if (typeof key !== "string") throw new Error("Invalid host session permission.");
    const parsed = parsePermissionKey(key);
    if (!parsed) throw new Error("Invalid host session permission.");
    if (!allowed.has(key)) continue;
    let grant = grants.get(parsed.path);
    if (!grant) {
      grant = { permissionId: 0, name: parsed.path, path: parsed.path, actions: [] };
      grants.set(parsed.path, grant);
    }
    if (!grant.actions.some(action => action.code === parsed.action))
      grant.actions.push({ actionId: 0, code: parsed.action, name: parsed.action });
  }
  return [...grants.values()];
}

export function hostEntryRoute(grants: PermissionGrant[]) {
  return buildAdminNavigation(permission => hasPermissionKey(grants, permission))[0]?.items[0]?.url ?? "/403";
}

export async function fetchHostSession() {
  const response = await fetch(mountedPath("/api/host-ui/session"), {
    credentials: "same-origin",
    redirect: "error",
    cache: "no-store",
    headers: { "X-HsSqlAgent-Ui": "1", Accept: "application/json" },
    signal: AbortSignal.timeout(10_000),
  });
  if (!response.ok || !response.headers.get("Content-Type")?.includes("application/json"))
    throw new Error("Host session unavailable.");
  const data: unknown = await response.json();
  if (!data || typeof data !== "object" || !("userName" in data) || typeof data.userName !== "string" || !("permissions" in data))
    throw new Error("Invalid host session response.");
  return { userName: data.userName, permissions: projectHostPermissions(data.permissions) };
}
