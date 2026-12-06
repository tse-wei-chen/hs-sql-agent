import { describe, expect, it } from "vitest";
import type { DmlReconciliationItem } from "@/api/dml-reconciliation";
import {
  buildDmlReconciliationRequest,
  canSubmitDmlReconciliation,
  dmlCommitEvidenceDescription,
  dmlWitnessStatusDescription,
  hasExplicitTimezone,
  witnessReviewIssue,
  permittedDmlResolutions,
  type DmlReconciliationForm,
} from "./dmlReconciliation";

const base: DmlReconciliationItem = {
  requestId: "approval-001",
  status: "OutcomeUnknown",
  updatedAt: "2026-10-21T09:22:30.123Z",
  createdAt: "2026-10-21T09:20:00.123Z",
  dbManagementId: 2,
  databaseProvider: "Sqlite",
  databaseIdentity: "inventory",
  statementCount: 2,
  commitEvidence: "PhysicalCommitUnknown",
  allowedResolutions: ["committed", "not_committed", "indeterminate"],
};

const form: DmlReconciliationForm = {
  resolution: "indeterminate",
  evidenceReference: "INC-123",
  note: "The operator checked an independent database log.",
  confirmation: base.requestId,
  confirmedIndependentReview: true,
};

describe("durable DML reconciliation operator guardrails", () => {
  it("never offers a resolution to an Executing or unknown state", () => {
    expect(permittedDmlResolutions({
      ...base, status: "Executing", commitEvidence: "WorkerFencingRequired",
      allowedResolutions: ["committed"],
    })).toEqual([]);
    expect(permittedDmlResolutions({ ...base, status: "FutureState" })).toEqual([]);
    expect(permittedDmlResolutions({ ...base, commitEvidence: "Unrecognized" })).toEqual([]);
    expect(dmlCommitEvidenceDescription("WorkerFencingRequired")).toContain("No settlement");
  });

  it("preserves confirmed COMMIT evidence for legacy and new uncertainty states", () => {
    for (const status of ["OutcomeUnknown", "ApprovalStateUnknown"]) {
      const item = {
        ...base, status, commitEvidence: "TargetCommitAcknowledged",
        allowedResolutions: ["committed", "not_committed", "indeterminate"] as DmlReconciliationItem["allowedResolutions"],
      };
      expect(permittedDmlResolutions(item)).toEqual(["committed"]);
      expect(canSubmitDmlReconciliation(item, form)).toBe(false);
      expect(canSubmitDmlReconciliation(item, { ...form, resolution: "committed" })).toBe(true);
    }
  });

  it("exposes rollback uncertainty separately from a lost COMMIT acknowledgement", () => {
    const item: DmlReconciliationItem = {
      ...base, status: "RollbackOutcomeUnknown",
      commitEvidence: "RollbackUnconfirmed",
    };
    expect(permittedDmlResolutions(item)).toEqual([
      "committed", "not_committed", "indeterminate",
    ]);
    expect(canSubmitDmlReconciliation(item, form)).toBe(true);
    expect(dmlCommitEvidenceDescription(item.commitEvidence)).toContain("could not confirm rollback");
    expect(permittedDmlResolutions({ ...item, status: "Executing" })).toEqual([]);
  });

  it("requires independent review, bounded evidence and exact request ID", () => {
    expect(canSubmitDmlReconciliation(base, form)).toBe(true);
    expect(canSubmitDmlReconciliation(base, { ...form, confirmedIndependentReview: false })).toBe(false);
    expect(canSubmitDmlReconciliation(base, { ...form, confirmation: "approval-00" })).toBe(false);
    expect(canSubmitDmlReconciliation(base, { ...form, evidenceReference: " " })).toBe(false);
    expect(canSubmitDmlReconciliation(base, { ...form, evidenceReference: "x".repeat(257) })).toBe(false);
    expect(canSubmitDmlReconciliation(base, { ...form, note: "x".repeat(701) })).toBe(false);
    expect(canSubmitDmlReconciliation(base, { ...form, resolution: "" })).toBe(false);
    expect(canSubmitDmlReconciliation(base, { ...form, resolution: "not_committed" })).toBe(true);
  });

  it("sends the exact inspected status and timezone-aware timestamp without recomputing it", () => {
    expect(buildDmlReconciliationRequest(base, {
      ...form, evidenceReference: " INC-123 ", note: " Reviewed logs ",
    })).toEqual({
      expectedStatus: "OutcomeUnknown",
      expectedUpdatedAt: base.updatedAt,
      resolution: "indeterminate",
      evidenceReference: "INC-123",
      note: "Reviewed logs",
    });
    expect(hasExplicitTimezone("2026-10-21T09:22:30Z")).toBe(true);
    expect(hasExplicitTimezone("2026-10-21T17:22:30+08:00")).toBe(true);
    expect(hasExplicitTimezone("2026-10-21T09:22:30")).toBe(false);
    expect(canSubmitDmlReconciliation(
      { ...base, updatedAt: "2026-10-21T09:22:30" }, form,
    )).toBe(false);
    expect(() => buildDmlReconciliationRequest(base,
      { ...form, confirmation: "wrong" })).toThrow("explicit confirmation");
  });

  it("hides contradictory attestations after inspecting a matching target witness", () => {
    expect(permittedDmlResolutions(base, true)).toEqual(["committed"]);
    expect(canSubmitDmlReconciliation(base, form, true)).toBe(false);
    expect(canSubmitDmlReconciliation(
      base, { ...form, resolution: "committed" }, true,
    )).toBe(true);
    expect(() => buildDmlReconciliationRequest(base, form, true))
      .toThrow("explicit confirmation");
    expect(permittedDmlResolutions(base, false)).toEqual([
      "committed", "not_committed", "indeterminate",
    ]);
  });

  it("exposes only the positive witness as committed and never treats absence as rollback proof", () => {
    expect(dmlWitnessStatusDescription("CommittedWitnessMatch")).toContain("positive COMMIT evidence");
    expect(dmlWitnessStatusDescription("NotObserved")).toContain("does NOT establish rollback");
    expect(dmlWitnessStatusDescription("TargetConfigurationChanged")).toContain("no target probe");
    expect(dmlWitnessStatusDescription("EvidenceMismatch")).toContain("does not match");
    expect(dmlWitnessStatusDescription("ReadUnavailable")).toContain("unknown");
    expect(dmlWitnessStatusDescription("UNKNOWN")).toContain("No physical transaction conclusion");
  });

  it("never enables an action absent from the server allowlist", () => {
    expect(permittedDmlResolutions({
      ...base, allowedResolutions: ["not_committed"],
    })).toEqual(["not_committed"]);
    expect(permittedDmlResolutions({
      ...base, allowedResolutions: [],
    })).toEqual([]);
    expect(permittedDmlResolutions({
      ...base, status: "ApprovalStateUnknown", commitEvidence: "PhysicalCommitUnknown",
    })).toEqual([]);
  });
});

describe("witness review identity", () => {
  it("requires refresh on changed approvals or loss of previously observed positive evidence", () => {
    const inspection = { requestId: base.requestId, approvalStatus: base.status, inspectedAt: base.updatedAt, witnessStatus: "CommittedWitnessMatch", matchingCommitWitness: true, limitation: "" };
    expect(witnessReviewIssue(base, inspection)).toBeNull();
    expect(witnessReviewIssue(base, { ...inspection, requestId: "other" })).toContain("Refresh");
    expect(witnessReviewIssue(base, { ...inspection, witnessStatus: "ApprovalChanged", matchingCommitWitness: false })).toContain("Refresh");
    expect(witnessReviewIssue(base, { ...inspection, witnessStatus: "NotObserved", matchingCommitWitness: false }, inspection)).toContain("conflicting evidence");
  });
});
