import { describe, expect, it } from "vitest";
import {
  buildAdminNavigation,
  isAdminNavigationActive,
  buildAdminBreadcrumbs,
} from "./adminNavigation";
import { canAccess, type PermissionGrant } from "./permissions";

const grants = (entries: [string, string][]): PermissionGrant[] =>
  entries.map(([path, action], index) => ({
    permissionId: index + 1,
    path,
    name: path,
    actions: [{ actionId: index + 1, code: action, name: action }],
  }));

describe("task-oriented administration navigation", () => {
  it("keeps every existing destination and its canonical permission in task groups", () => {
    const groups = buildAdminNavigation(() => true);
    expect(groups.map(group => group.title)).toEqual(["Workspace", "Governance", "Administration"]);
    expect(groups.flatMap(group => group.items.map(item => [item.url, item.permission]))).toEqual([
      ["/home", "/home.view"],
      ["/runtime/db-management", "/runtime/db-management.view"],
      ["/runtime/custom-tools", "/runtime/custom-tools.view"],
      ["/runtime/mcp-keys", "/runtime/mcp-keys.view"],
      ["/runtime/mcp-playground", "/runtime/mcp-keys.view"],
      ["/runtime/sql-inspector", "/runtime/security.view"],
      ["/runtime/dml-reconciliation", "/runtime/security.edit"],
      ["/runtime/audit", "/runtime/audit.view"],
      ["/runtime/security", "/runtime/security.view"],
      ["/runtime/management-api-keys", "/runtime/security.edit"],
      ["/runtime/operability", "/runtime/operability.view"],
      ["/auth/user", "/auth/user.view"],
      ["/auth/role", "/auth/role.view"],
    ]);
  });

  it("filters items and empty groups using canonical grants, not the destination URL", () => {
    const reader = grants([["/runtime/db-management", "view"], ["/runtime/security", "view"]]);
    const groups = buildAdminNavigation(permission => canAccess(reader, permission));
    expect(groups.map(group => [group.title, group.items.map(item => item.url)])).toEqual([
      ["Workspace", ["/runtime/db-management", "/runtime/sql-inspector"]],
      ["Governance", ["/runtime/security"]],
    ]);
    const editor = grants([["/runtime/security", "edit"]]);
    expect(buildAdminNavigation(permission => canAccess(editor, permission)).flatMap(group => group.items.map(item => item.url))).toEqual([
      "/runtime/dml-reconciliation", "/runtime/management-api-keys",
    ]);
    expect(buildAdminNavigation(() => false)).toEqual([]);
  });

  it("keeps database navigation active for nested routes without matching unrelated prefixes", () => {
    expect(isAdminNavigationActive("/runtime/db-management/42/semantic", "/runtime/db-management")).toBe(true);
    expect(isAdminNavigationActive("/runtime/mcp-keys/", "/runtime/mcp-keys")).toBe(true);
    expect(isAdminNavigationActive("/runtime/db-management-extra", "/runtime/db-management")).toBe(false);
  });

  it("uses the same task labels for breadcrumbs and links a permitted parent only", () => {
    const path = "/runtime/db-management/42/semantic";
    expect(buildAdminBreadcrumbs(path, () => true)).toEqual([
      { title: "Workspace", url: "", isClickable: false },
      { title: "Databases", url: "/runtime/db-management", isClickable: true },
      { title: "Semantic Layer", url: path, isClickable: false },
    ]);
    expect(buildAdminBreadcrumbs(path, permission => permission === "/runtime/db-management/semantic.view")[1]?.isClickable).toBe(false);
    expect(buildAdminBreadcrumbs("/runtime/mcp-keys", () => true).at(-1)?.title).toBe("MCP Keys");
  });

  it("preserves overview and account without inventing a clickable route", () => {
    expect(buildAdminBreadcrumbs("/home", () => true)).toEqual([{ title: "Overview", url: "/home", isClickable: false }]);
    expect(buildAdminBreadcrumbs("/account", () => false)).toEqual([{ title: "Account", url: "/account", isClickable: false }]);
  });
});
