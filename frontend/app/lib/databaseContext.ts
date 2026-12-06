import { Permissions } from "./permissions";

export function parseDatabaseContextId(value: unknown): number | null {
  if (typeof value !== "string" || !/^[1-9][0-9]*$/.test(value)) return null;
  const id = Number(value);
  return Number.isInteger(id) && id <= 2147483647 ? id : null;
}

export function buildDatabaseTasks(id: number, can: (permission: string) => boolean) {
  return [
    { title: "Custom Tools", description: "Review draft database bindings and create a SQL-backed tool.", to: `/runtime/custom-tools?databaseId=${id}`, permission: Permissions.Runtime.CustomTools.View },
    { title: "MCP Keys", description: "Review issued keys bound to this database.", to: `/runtime/mcp-keys?databaseId=${id}`, permission: Permissions.Runtime.McpKeys.View },
    { title: "Semantic Layer", description: "Describe tables, columns, relationships and metrics.", to: `/runtime/db-management/${id}/semantic`, permission: Permissions.Runtime.DbManagement.Semantic.View },
    { title: "SQL Inspector", description: "Compile SQL against this database profile without executing the submitted SQL.", to: `/runtime/sql-inspector?databaseId=${id}`, permission: Permissions.Runtime.Security.View },
    { title: "Audit Logs", description: "Inspect recorded activity for this database.", to: `/runtime/audit?dbManagementId=${id}`, permission: Permissions.Runtime.Audit.View },
  ].filter(task => can(task.permission));
}

export function filterDatabaseRecords<T extends { dbManagementId?: number | null }>(
  records: readonly T[],
  context: unknown,
): readonly T[] {
  if (context === undefined) return records;
  const id = parseDatabaseContextId(context);
  return id === null ? [] : records.filter(record => record.dbManagementId === id);
}
