type JsonRecord = Record<string, unknown>;

const isRecord = (value: unknown): value is JsonRecord =>
  value !== null && typeof value === "object" && !Array.isArray(value);

const rowCount = (value: unknown): number | null =>
  typeof value === "number" && Number.isSafeInteger(value) && value >= 0 ? value : null;

export function describeDmlOutcome(payload: unknown) {
  const data = isRecord(payload) ? payload : {};
  const { status, committed, commitConfirmed, approvalDecision } = data;
  const kind = status === "committed" && committed === true && commitConfirmed === true && approvalDecision === "approved"
    ? "committed"
    : committed === false && commitConfirmed === false && (status === "pending" || status === "rejected") && approvalDecision === status
      ? status
      : status === "failed" && committed === false && commitConfirmed === false
        ? "failed"
        : "unknown";

  const labels = {
    committed: "Commit confirmed",
    pending: "Approval pending",
    rejected: "Approval rejected",
    failed: "DML failed",
    unknown: "Transaction outcome unconfirmed",
  };
  const details = {
    committed: "The runtime confirmed the target commit. Approval alone would not establish this outcome.",
    pending: "The runtime reported pending approval, not a committed transaction. Follow the configured approval provider; do not submit the same mutation again while it is pending.",
    rejected: "The approval was rejected. The reported row count describes the preview, not committed changes.",
    failed: "The runtime reported failure, not a confirmed commit. Inspect the error and approval evidence before any further mutation; this is not retry authorization.",
    unknown: "Commit or rollback is not established by the available response. Do not retry. Review the target database and approval evidence before further mutation.",
  };
  const requestId = typeof data.approvalRequestId === "string" && data.approvalRequestId.trim()
    ? data.approvalRequestId
    : null;
  return {
    kind,
    label: labels[kind],
    detail: details[kind],
    countLabel: kind === "committed" ? "Confirmed affected rows" : kind === "pending" || kind === "rejected" ? "Preview affected rows" : "Reported affected rows (not confirmed)",
    affectedRows: rowCount(data.affectedRows),
    statementCount: rowCount(data.statementCount),
    approvalDecision: typeof approvalDecision === "string" ? approvalDecision : null,
    requestId,
    externalReference: typeof data.approvalExternalReference === "string" ? data.approvalExternalReference : null,
    approvalWaitDurationMs: rowCount(data.approvalWaitDurationMs),
    errorCode: isRecord(data.error) && typeof data.error.code === "string" ? data.error.code : null,
    errorStage: isRecord(data.error) && typeof data.error.stage === "string" ? data.error.stage : null,
    message: typeof data.message === "string" ? data.message : null,
  };
}

interface PreviewStatement {
  index: number;
  operation: string;
  table: string;
  affectedRows: number;
  preview: JsonRecord[];
}

function previewStatement(data: unknown, index: number): PreviewStatement | null {
  if (!isRecord(data) || typeof data.operation !== "string" || typeof data.table !== "string") return null;
  const count = rowCount(data.affectedRows);
  if (count === null || !Array.isArray(data.preview) || !data.preview.every(isRecord)) return null;
  return { index, operation: data.operation, table: data.table, affectedRows: count, preview: data.preview };
}

export function parseDmlPreview(text?: string): { statements: PreviewStatement[]; totalAffectedRows: number } | null {
  try {
    const data: unknown = JSON.parse(text ?? "");
    if (!isRecord(data) || data.committed !== false) return null;
    if (!Object.hasOwn(data, "statements")) {
      const statement = previewStatement(data, 1);
      return statement ? { statements: [statement], totalAffectedRows: statement.affectedRows } : null;
    }
    const total = rowCount(data.totalAffectedRows);
    if (total === null || !Array.isArray(data.statements) || data.statements.length < 2 ||
        data.statementCount !== data.statements.length) return null;
    const statements: PreviewStatement[] = [];
    for (const [i, raw] of data.statements.entries()) {
      if (!isRecord(raw) || raw.index !== i + 1) return null;
      const statement = previewStatement(raw, i + 1);
      if (!statement) return null;
      statements.push(statement);
    }
    return { statements, totalAffectedRows: total };
  } catch {
    return null;
  }
}

export function filterReconciliationRequests<T extends { requestId: string }>(items: readonly T[], context: unknown): readonly T[] {
  if (context === undefined) return items;
  return typeof context === "string" && context.length > 0 ? items.filter(item => item.requestId === context) : [];
}
