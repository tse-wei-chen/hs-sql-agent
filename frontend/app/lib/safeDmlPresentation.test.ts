import { describe, expect, it } from "vitest";
import { describeDmlOutcome, parseDmlPreview, filterReconciliationRequests } from "./safeDmlPresentation";

const outcome = { status: "committed", committed: true, commitConfirmed: true, affectedRows: 2, statementCount: 1, approvalDecision: "approved", approvalRequestId: "approval-1", returnedRows: [] };

describe("safe DML presentation", () => {
  it("requires explicit consistent commit evidence before labeling a committed result", () => {
    expect(describeDmlOutcome(outcome).kind).toBe("committed");
    for (const commitConfirmed of [false, null, undefined]) expect(describeDmlOutcome({ ...outcome, commitConfirmed }).kind).toBe("unknown");
    expect(describeDmlOutcome({ ...outcome, committed: false }).kind).toBe("unknown");
  });
  it("separates preview counts and pending or rejected approval from confirmed mutations", () => {
    for (const status of ["pending", "rejected"]) {
      const result = describeDmlOutcome({ ...outcome, status, committed: false, commitConfirmed: false, approvalDecision: status });
      expect(result.kind).toBe(status);
      expect(result.countLabel).toBe("Preview affected rows");
    }
  });
  it("never turns unknown, failed, or inconsistent evidence into retry permission", () => {
    for (const status of ["outcome_unknown", "failed", "future_status"]) {
      const result = describeDmlOutcome({ ...outcome, status, committed: false, commitConfirmed: null });
      expect(result.kind).toBe("unknown");
      expect(result.detail).toContain("Do not retry");
      expect(result.countLabel).toBe("Reported affected rows (not confirmed)");
    }
    expect(describeDmlOutcome({ ...outcome, status: "failed", committed: false, commitConfirmed: false }).kind).toBe("failed");
  });
  it("accepts only explicit non-committing single or batch preview data", () => {
    const statement = { operation: "Delete", table: "orders", affectedRows: 2, preview: [{ id: 1 }] };
    expect(parseDmlPreview(JSON.stringify({ ...statement, committed: false }))?.statements[0]).toEqual({ ...statement, index: 1 });
    expect(parseDmlPreview(JSON.stringify({ committed: false, statementCount: 2, totalAffectedRows: 4, statements: [{ ...statement, index: 1 }, { ...statement, index: 2 }] }))?.totalAffectedRows).toBe(4);
    expect(parseDmlPreview(JSON.stringify({ ...statement, committed: true }))).toBeNull();
    expect(parseDmlPreview(JSON.stringify({ ...statement, committed: false, affectedRows: -1 }))).toBeNull();
    expect(parseDmlPreview(JSON.stringify({ committed: false, statementCount: 2, totalAffectedRows: 4, statements: [{ ...statement, index: 1 }] }))).toBeNull();
  });
  it("filters reconciliation inventory by exact request identity without falling back", () => {
    const items = [{ requestId: "approval-1" }, { requestId: "approval-10" }];
    expect(filterReconciliationRequests(items, undefined)).toEqual(items);
    expect(filterReconciliationRequests(items, "approval-1")).toEqual([items[0]]);
    expect(filterReconciliationRequests(items, ["approval-1"])).toEqual([]);
    expect(filterReconciliationRequests(items, "missing")).toEqual([]);
  });
});
