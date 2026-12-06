import { describe, expect, it } from "vitest";
import { initialExplainDatabase, resolveExplainScope, diagnosticLocation, filterCapabilityEvidence, sameExplainRequest } from "./sqlExplainPresentation";
import type { SqlExplainContext, SqlExplainRequest, SqlExplainCapability } from "../api/security";

const context: SqlExplainContext = {
  databases: [{ id: 1, name: "Sales", sqlProvider: "Postgres" }, { id: 2, name: "Orders", sqlProvider: "Sqlite" }],
  accessKeys: [{ id: 10, name: "reader", dbManagementId: 1, isActive: true, isExpired: false }],
};

describe("SQL Inspector", () => {
  it("honors explicit database context without silently falling back", () => {
    expect(initialExplainDatabase(context, undefined)?.id).toBe(1);
    expect(initialExplainDatabase(context, "2")?.id).toBe(2);
    for (const input of ["99", "2x", null, ["2"]]) expect(initialExplainDatabase(context, input)).toBeUndefined();
  });

  it("distinguishes intentional global policy from invalid or mismatched key selections", () => {
    expect(resolveExplainScope(context, 1, "Global policy only")).toEqual({ valid: true, accessKeyId: null });
    expect(resolveExplainScope(context, 1, "reader · #10")).toEqual({ valid: true, accessKeyId: 10 });
    expect(resolveExplainScope(context, 2, "reader · #10")).toEqual({ valid: false });
    expect(resolveExplainScope(context, 1, "unknown")).toEqual({ valid: false });
  });

  it("locates only valid UTF-16 diagnostic spans in the submitted SQL", () => {
    expect(diagnosticLocation("SELECT '😀'\nFROM x", { start: 12, length: 4, end: 16 })).toEqual({ line: 2, column: 1, text: "FROM", start: 12, end: 16 });
    expect(diagnosticLocation("SELECT", { start: 8, length: 1 })).toBeNull();
    expect(diagnosticLocation("SELECT", { start: 2, length: 2, end: 3 })).toBeNull();
    expect(diagnosticLocation("SELECT", { start: -1, length: 1 })).toBeNull();
    expect(diagnosticLocation("DELETE FROM a; DELETE FROM b", { start: 0, length: 6 }, "DML")).toBeNull();
  });

  it("filters matrix entries without confusing provider capabilities with per-statement checks", () => {
    const entries: SqlExplainCapability[] = [
      { side: "Target", id: "query.cte", category: "Query", status: "Supported", detail: "Common table expression" },
      { side: "Target", id: "query.window", category: "Query", status: "Rejected", detail: "Requires profile" },
    ];
    expect(filterCapabilityEvidence(entries, "WINDOW", "All")).toEqual([entries[1]]);
    expect(filterCapabilityEvidence(entries, "", "Rejected")).toEqual([entries[1]]);
    expect(filterCapabilityEvidence(entries, "cte", "Rejected")).toEqual([]);
  });

  it("binds a result to the exact submitted SQL, scope, type and dialect", () => {
    const request: SqlExplainRequest = { dbManagementId: 1, sql: "SELECT 1", statementType: "Query", sourceDialect: "Postgres", accessKeyId: 10 };
    expect(sameExplainRequest(request, { ...request })).toBe(true);
    for (const changed of [{ sql: "SELECT 2" }, { dbManagementId: 2 }, { accessKeyId: null }, { sourceDialect: "Sqlite" }, { statementType: "DML" as const }]) {
      expect(sameExplainRequest(request, { ...request, ...changed })).toBe(false);
    }
  });
});
