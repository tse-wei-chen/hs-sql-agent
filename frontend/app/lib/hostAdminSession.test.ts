import { describe, expect, it } from "vitest";
import { projectHostPermissions, hostEntryRoute } from "./hostAdminSession";

describe("host admin session", () => {
  it("projects exact runtime permissions without inventing identity or write grants", () => {
    const grants = projectHostPermissions(["/runtime/db-management.view", "/runtime/db-management.view", "/auth/user.view", "/runtime/db-management.evil", "/home.view"]);
    expect(grants.map(grant => [grant.path, grant.actions.map(action => action.code)])).toEqual([
      ["/runtime/db-management", ["view"]], ["/home", ["view"]],
    ]);
    expect(hostEntryRoute(grants)).toBe("/home");
  });
  it("starts a restricted host user at their first authorized workspace", () => {
    expect(hostEntryRoute(projectHostPermissions(["/runtime/mcp-keys.view"]))).toBe("/runtime/mcp-keys");
    expect(hostEntryRoute([])).toBe("/403");
  });
  it("rejects malformed session permission payloads", () => {
    for (const value of [null, {}, [1], ["view"]]) expect(() => projectHostPermissions(value)).toThrow();
  });
});
