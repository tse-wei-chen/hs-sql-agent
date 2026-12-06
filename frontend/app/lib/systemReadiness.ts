import type { RuntimeDoctorResponse } from "@/api/doctor";

export interface SystemReadinessInput {
  includeConfiguration: boolean;
  doctor?: RuntimeDoctorResponse | null;
  databaseCount: number;
  singleDatabaseId?: number;
  canCreateDatabase?: boolean;
  canCreateKey?: boolean;
  activeKeyCount: number;
  mcpEndpoint?: string | null;
  hasObservedAgentRequest: boolean;
}

export interface SystemReadinessStep {
  id: string;
  title: string;
  description: string;
  complete: boolean;
  to: string;
  action: string;
}

export const buildSystemReadinessSteps = (
  input: SystemReadinessInput,
): SystemReadinessStep[] => {
  const steps: SystemReadinessStep[] = [];

  if (input.includeConfiguration) {
    const errors = input.doctor?.checks.filter((check) => check.status === "Error").length;
    const warnings = input.doctor?.checks.filter((check) => check.status === "Warning").length;
    const complete = input.doctor != null && (errors ?? 0) === 0;
    const description = !input.doctor
      ? "Run Configuration Doctor to validate deployment and security prerequisites."
      : (errors ?? 0) > 0
        ? `${errors} blocking configuration issue(s) must be fixed before launch.`
        : (warnings ?? 0) > 0
          ? `No blocking configuration errors; ${warnings} warning(s) still deserve operator review.`
          : "Configuration Doctor reports a healthy deployment posture.";

    steps.push({
      id: "configuration",
      title: "Clear deployment blockers",
      description,
      complete,
      to: "/runtime/operability",
      action: complete ? "Review doctor" : "Run doctor",
    });
  }

  steps.push({
    id: "database",
    title: "Register a database",
    description: input.databaseCount > 0
      ? `${input.databaseCount} database connection(s) registered. Registration alone does not verify connectivity.`
      : input.canCreateDatabase === false
        ? "Ask an administrator to register a database connection."
        : "Add a database connection and use its connection test before saving.",
    complete: input.databaseCount > 0,
    to: "/runtime/db-management",
    action: input.canCreateDatabase === false ? "View databases" : input.databaseCount > 0 ? "Manage databases" : "Add database",
  });

  const endpoint = input.mcpEndpoint?.trim() ?? "";
  steps.push({
    id: "endpoint",
    title: "Configure the MCP public endpoint",
    description: endpoint
      ? `Configured endpoint: ${endpoint}. Reachability from your client is not verified here.`
      : "The externally reachable MCP endpoint is not available to client onboarding yet.",
    complete: endpoint.length > 0,
    to: endpoint || !input.includeConfiguration ? "/runtime/mcp-keys" : "/runtime/operability",
    action: endpoint ? "Review client setup" : input.includeConfiguration ? "Review endpoint" : "View client setup",
  });

  steps.push({
    id: "key",
    title: "Issue an MCP access key",
    description: input.activeKeyCount === 0 && input.canCreateKey === false
      ? "Ask an administrator to issue a valid database-bound key. Start with the four default read/query tools."
      : "Start with the four default read/query tools; enable DML or DDL only when needed, with separate approvals for writes and schema changes.",
    complete: input.activeKeyCount > 0,
    to: input.activeKeyCount === 0 && input.canCreateKey !== false && input.singleDatabaseId !== undefined
      ? `/runtime/mcp-keys?databaseId=${input.singleDatabaseId}`
      : "/runtime/mcp-keys",
    action: input.canCreateKey === false ? "View keys" : input.activeKeyCount > 0 ? "Manage keys" : "Issue key",
  });

  steps.push({
    id: "request",
    title: "Connect your first MCP client",
    description: input.hasObservedAgentRequest
      ? "An authenticated MCP request was observed. This does not prove SQL execution succeeded."
      : "Save the one-time client configuration, connect your MCP client, and refresh after an authenticated request. Then ask it to list tables and run a read-only query.",
    complete: input.hasObservedAgentRequest,
    to: "/runtime/mcp-keys",
    action: input.hasObservedAgentRequest ? "View key usage" : "Connect client",
  });

  return steps;
};

export function resolveFirstRunKeyState(
  keys: readonly {
    isActive: boolean;
    isExpired: boolean;
    dbManagementId?: number | null;
    lastUsedAt?: string | null;
  }[],
  registeredDatabaseIds: readonly number[],
) {
  const registered = new Set(registeredDatabaseIds);
  const active = keys.filter(key =>
    key.isActive && !key.isExpired && key.dbManagementId != null && registered.has(key.dbManagementId),
  );
  return {
    activeKeyCount: active.length,
    hasObservedAgentRequest: active.some(key => Boolean(key.lastUsedAt)),
  };
}
