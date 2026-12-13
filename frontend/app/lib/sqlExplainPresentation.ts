import type {
  SqlExplainAccessKeyOption,
  SqlExplainContext,
  SqlExplainDatabaseOption,
  SqlExplainResult,
  SqlExplainRequest,
  SqlExplainDiagnostic,
  SqlExplainCapability,
} from "@/api/security";
import { parseDatabaseContextId } from "./databaseContext";

export const GLOBAL_POLICY_LABEL = "Global policy only";

export const databaseLabel = (database: SqlExplainDatabaseOption) =>
  `${database.name} · ${database.sqlProvider} · #${database.id}`;

export const accessKeyLabel = (key: SqlExplainAccessKeyOption) =>
  `${key.name} · #${key.id}${!key.isActive || key.isExpired ? " · inactive" : ""}`;

export const databaseOptions = (context: SqlExplainContext) =>
  context.databases.map(databaseLabel);

export const accessKeyOptions = (context: SqlExplainContext, dbManagementId?: number) => [
  GLOBAL_POLICY_LABEL,
  ...context.accessKeys
    .filter(key => key.dbManagementId === dbManagementId)
    .map(accessKeyLabel),
];

export const resolveDatabase = (
  context: SqlExplainContext,
  label: string,
): SqlExplainDatabaseOption | undefined =>
  context.databases.find(database => databaseLabel(database) === label);

export const resolveAccessKey = (
  context: SqlExplainContext,
  label: string,
): SqlExplainAccessKeyOption | undefined =>
  label === GLOBAL_POLICY_LABEL
    ? undefined
    : context.accessKeys.find(key => accessKeyLabel(key) === label);

export const explainOutcome = (result: SqlExplainResult) => {
  if (result.success) {
    return {
      label: "Translated",
      tone: "success" as const,
      detail: `${result.sourceDialect} → ${result.targetProvider}`,
    };
  }

  return {
    label: result.failure?.stage === "Authorization" ? "Denied" : "Rejected",
    tone: "danger" as const,
    detail: result.failure
      ? `${result.failure.stage} · ${result.failure.code}`
      : "Simulation rejected",
  };
};

export const formatParameterValue = (value: unknown) => {
  if (typeof value === "string") return JSON.stringify(value);
  if (value === null) return "null";
  if (typeof value === "object") return JSON.stringify(value);
  return String(value);
};

export function initialExplainDatabase(context: SqlExplainContext, requested: unknown) {
  if (requested === undefined) return context.databases[0];
  const id = parseDatabaseContextId(requested);
  return context.databases.find(database => database.id === id);
}

export function resolveExplainScope(context: SqlExplainContext, databaseId: number, label: string):
  { valid: true; accessKeyId: number | null } | { valid: false } {
  if (label === GLOBAL_POLICY_LABEL) return { valid: true, accessKeyId: null };
  const key = resolveAccessKey(context, label);
  return key && key.dbManagementId === databaseId
    ? { valid: true, accessKeyId: key.id }
    : { valid: false };
}

// Source spans are UTF-16 offsets; never clamp invalid spans into unrelated SQL.
export function diagnosticLocation(sql: string, diagnostic: Pick<SqlExplainDiagnostic, "start" | "length" | "end">, statementType: string = "Query") {
  // DML batches parse trimmed statement segments independently; no segment index is returned.
  if (statementType !== "Query") return null;
  const { start, length } = diagnostic;
  if (typeof start !== "number" || typeof length !== "number" || !Number.isInteger(start) || !Number.isInteger(length) || start < 0 || length < 0) return null;
  const end = start + length;
  if (end > sql.length || (diagnostic.end != null && diagnostic.end !== end)) return null;
  const prefix = sql.slice(0, start);
  const lines = prefix.split(/\r\n|\n|\r/);
  return { line: lines.length, column: (lines.at(-1)?.length ?? 0) + 1, text: sql.slice(start, end), start, end };
}

export function filterCapabilityEvidence(entries: readonly SqlExplainCapability[], search: string, status: string) {
  const query = search.trim().toLowerCase();
  return entries.filter(entry => (status === "All" || entry.status === status) &&
    [entry.id, entry.category, entry.detail].some(value => value.toLowerCase().includes(query)));
}

export function sameExplainRequest(left: SqlExplainRequest, right: SqlExplainRequest) {
  return left.dbManagementId === right.dbManagementId && left.sql === right.sql &&
    left.statementType === right.statementType && left.sourceDialect === right.sourceDialect &&
    left.accessKeyId === right.accessKeyId;
}
