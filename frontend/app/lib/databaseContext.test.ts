import { describe, expect, it } from "vitest";
import { buildDatabaseTasks, parseDatabaseContextId, filterDatabaseRecords } from "./databaseContext";

describe("database context", () => {
  it("accepts only a positive canonical database ID within the server integer range", () => {
    expect(parseDatabaseContextId("42")).toBe(42);
    for (const value of [undefined, null, "", "0", "-1", "042", "1e2", "42x", "2147483648", ["42"]]) {
      expect(parseDatabaseContextId(value)).toBeNull();
    }
  });

  it("links only to existing tasks, retaining the database ID and canonical permissions", () => {
    expect(buildDatabaseTasks(42, () => true).map(task => [task.title, task.to])).toEqual([
      ["Custom Tools", "/runtime/custom-tools?databaseId=42"],
      ["MCP Keys", "/runtime/mcp-keys?databaseId=42"],
      ["Semantic Layer", "/runtime/db-management/42/semantic"],
      ["SQL Inspector", "/runtime/sql-inspector?databaseId=42"],
      ["Audit Logs", "/runtime/audit?dbManagementId=42"],
    ]);
    expect(buildDatabaseTasks(42, permission => permission === "/runtime/db-management/semantic.view").map(task => task.title)).toEqual(["Semantic Layer"]);
    expect(buildDatabaseTasks(42, () => false)).toEqual([]);
  });

  it("never displays unbound or other database records in an explicit context", () => {
    const records = [{ id: 1, dbManagementId: 42 }, { id: 2, dbManagementId: 7 }, { id: 3, dbManagementId: null }];
    expect(filterDatabaseRecords(records, undefined)).toEqual(records);
    expect(filterDatabaseRecords(records, "42")).toEqual([records[0]]);
    expect(filterDatabaseRecords(records, "99")).toEqual([]);
    expect(filterDatabaseRecords(records, ["42"])).toEqual([]);
  });
});
