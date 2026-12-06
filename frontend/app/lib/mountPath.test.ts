import { describe, expect, it } from "vitest";
import { mountedPath, mountStorageKey } from "./mountPath";

describe("mount path contract", () => {
  it("keeps root behavior and joins a nested mount without changing canonical paths", () => {
    expect(mountedPath("/api", "/")).toBe("/api");
    expect(mountedPath("/mcp", "/apps/sql-agent/")).toBe("/apps/sql-agent/mcp");
    expect(mountedPath("/favicon.svg", "/sql-agent/")).toBe("/sql-agent/favicon.svg");
    expect(mountStorageKey("accessToken", "/")).toBe("accessToken");
    expect(mountStorageKey("accessToken", "/sql-agent/")).not.toBe(mountStorageKey("accessToken", "/other/"));
  });
  it("rejects external or malformed base paths instead of sending credentials elsewhere", () => {
    for (const base of ["//example.com/", "https://example.com/", "/a/../b/", "/a%2fb/", "/a?b/"]) {
      expect(() => mountedPath("/api", base)).toThrow();
    }
  });
});
