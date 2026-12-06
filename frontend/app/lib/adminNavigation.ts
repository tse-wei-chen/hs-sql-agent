import { Permissions } from "./permissions";

const groups = [
  {
    title: "Workspace",
    items: [
      { title: "Overview", url: "/home", permission: Permissions.Home.View },
      { title: "Databases", url: "/runtime/db-management", permission: Permissions.Runtime.DbManagement.View },
      { title: "Custom Tools", url: "/runtime/custom-tools", permission: Permissions.Runtime.CustomTools.View },
      { title: "MCP Keys", url: "/runtime/mcp-keys", permission: Permissions.Runtime.McpKeys.View },
      { title: "MCP Playground", url: "/runtime/mcp-playground", permission: Permissions.Runtime.McpKeys.View },
      { title: "SQL Inspector", url: "/runtime/sql-inspector", permission: Permissions.Runtime.Security.View },
    ],
  },
  {
    title: "Governance",
    items: [
      { title: "DML Reconciliation", url: "/runtime/dml-reconciliation", permission: Permissions.Runtime.Security.Edit },
      { title: "Audit Logs", url: "/runtime/audit", permission: Permissions.Runtime.Audit.View },
      { title: "Security Policy", url: "/runtime/security", permission: Permissions.Runtime.Security.View },
    ],
  },
  {
    title: "Administration",
    items: [
      { title: "Management API Keys", url: "/runtime/management-api-keys", permission: Permissions.Runtime.Security.Edit },
      { title: "Operability", url: "/runtime/operability", permission: Permissions.Runtime.Operability.View },
      { title: "Users", url: "/auth/user", permission: Permissions.Auth.User.View },
      { title: "Roles", url: "/auth/role", permission: Permissions.Auth.Role.View },
    ],
  },
];

export function buildAdminNavigation(can: (permission: string) => boolean) {
  return groups
    .map(group => ({ ...group, items: group.items.filter(item => can(item.permission)) }))
    .filter(group => group.items.length > 0);
}

export function isAdminNavigationActive(path: string, url: string): boolean {
  return path === url || path.startsWith(url + "/");
}

interface AdminBreadcrumb {
  title: string;
  url: string;
  isClickable: boolean;
}

export function buildAdminBreadcrumbs(
  path: string,
  can: (permission: string) => boolean,
): AdminBreadcrumb[] {
  const normalized = path.replace(/\/+$/, "") || "/";
  if (normalized === "/" || normalized === "/home") {
    return [{ title: "Overview", url: "/home", isClickable: false }];
  }

  for (const group of groups) {
    const item = group.items.find(candidate => isAdminNavigationActive(normalized, candidate.url));
    if (!item) continue;

    const nested = normalized !== item.url;
    const crumbs: AdminBreadcrumb[] = [
      { title: group.title, url: "", isClickable: false },
      { title: item.title, url: item.url, isClickable: nested && can(item.permission) },
    ];
    if (nested) {
      const segment = normalized.split("/").at(-1) ?? "";
      crumbs.push({
        title: segment === "semantic" ? "Semantic Layer" : item.url === "/runtime/db-management" && /^\d+$/.test(segment) ? "Database workspace" : humanize(segment),
        url: normalized,
        isClickable: false,
      });
    }
    return crumbs;
  }

  return [{
    title: humanize(normalized.split("/").at(-1) ?? ""),
    url: normalized,
    isClickable: false,
  }];
}

function humanize(segment: string): string {
  return segment.charAt(0).toUpperCase() + segment.slice(1).replace(/-/g, " ");
}
