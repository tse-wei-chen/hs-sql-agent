import { describe, expect, it } from "vitest";
import type { RuntimeDoctorResponse } from "@/api/doctor";
import { buildSystemReadinessSteps, resolveFirstRunKeyState } from "./systemReadiness";

const doctor = (
  status: "Healthy" | "Warning" | "Error",
): RuntimeDoctorResponse => ({
  overallStatus: status,
  environment: "Production",
  deploymentMode: "SingleNode",
  generatedAtUtc: "2026-09-08T00:00:00Z",
  checks:
    status === "Healthy"
      ? [{ id: "security.jwt", category: "Security", status: "Healthy", title: "JWT", detail: "ok" }]
      : [{ id: "security.jwt", category: "Security", status, title: "JWT", detail: status.toLowerCase() }],
});

describe("system readiness", () => {
  it("builds the complete launch path from doctor through first request", () => {
    const steps = buildSystemReadinessSteps({
      includeConfiguration: true,
      doctor: doctor("Healthy"),
      databaseCount: 1,
      activeKeyCount: 1,
      mcpEndpoint: "https://sql.example.com/mcp",
      hasObservedAgentRequest: true,
    });

    expect(steps.map((step) => step.id)).toEqual([
      "configuration",
      "database",
      "endpoint",
      "key",
      "request",
    ]);
    expect(steps.every((step) => step.complete)).toBe(true);
    expect(steps.find((step) => step.id === "key")?.description).toContain("DML or DDL");
    expect(steps.find((step) => step.id === "endpoint")?.title).toBe("Configure the MCP public endpoint");
    expect(steps.find((step) => step.id === "request")?.title).toBe("Connect your first MCP client");
    expect(steps.find((step) => step.id === "request")?.description).toContain("does not prove SQL execution");
  });

  it("treats warnings as reviewable but errors as launch blockers", () => {
    const warningStep = buildSystemReadinessSteps({
      includeConfiguration: true,
      doctor: doctor("Warning"),
      databaseCount: 1,
      activeKeyCount: 1,
      mcpEndpoint: "https://sql.example.com/mcp",
      hasObservedAgentRequest: false,
    })[0];
    const errorStep = buildSystemReadinessSteps({
      includeConfiguration: true,
      doctor: doctor("Error"),
      databaseCount: 1,
      activeKeyCount: 1,
      mcpEndpoint: "https://sql.example.com/mcp",
      hasObservedAgentRequest: false,
    })[0];

    expect(warningStep?.complete).toBe(true);
    expect(warningStep?.description).toContain("warning");
    expect(errorStep?.complete).toBe(false);
    expect(errorStep?.description).toContain("blocking");
  });

  it("keeps endpoint and request readiness independently visible", () => {
    const steps = buildSystemReadinessSteps({
      includeConfiguration: false,
      databaseCount: 1,
      activeKeyCount: 1,
      mcpEndpoint: "",
      hasObservedAgentRequest: false,
    });

    expect(steps.map((step) => step.id)).toEqual([
      "database",
      "endpoint",
      "key",
      "request",
    ]);
    expect(steps.find((step) => step.id === "endpoint")?.complete).toBe(false);
    expect(steps.find((step) => step.id === "request")?.complete).toBe(false);
  });

  it("guides a new operator to the missing prerequisite without claiming connectivity", () => {
    const steps = buildSystemReadinessSteps({
      includeConfiguration: false,
      databaseCount: 0,
      activeKeyCount: 0,
      mcpEndpoint: "",
      hasObservedAgentRequest: false,
      canCreateDatabase: false,
      canCreateKey: false,
    });

    expect(steps[0]).toMatchObject({ id: "database", action: "View databases", complete: false });
    expect(steps.find(step => step.id === "endpoint")).toMatchObject({ to: "/runtime/mcp-keys", complete: false });
    expect(steps.find(step => step.id === "key")?.action).toBe("View keys");
    expect(steps.find(step => step.id === "key")?.description).toContain("administrator");
  });

  it("links a single registered database to the existing key issuance form", () => {
    const steps = buildSystemReadinessSteps({
      includeConfiguration: true,
      doctor: doctor("Healthy"),
      databaseCount: 1,
      singleDatabaseId: 42,
      activeKeyCount: 0,
      mcpEndpoint: "https://sql.example.com/mcp",
      hasObservedAgentRequest: false,
      canCreateKey: true,
    });

    expect(steps.find(step => step.id === "database")?.description).toContain("registered");
    expect(steps.find(step => !step.complete)).toMatchObject({
      id: "key", to: "/runtime/mcp-keys?databaseId=42", action: "Issue key",
    });
  });
});

describe("first-run key evidence", () => {
  it("ignores expired, revoked, and orphaned keys even if they were previously used", () => {
    expect(resolveFirstRunKeyState([
      { isActive: true, isExpired: true, dbManagementId: 42, lastUsedAt: "used" },
      { isActive: false, isExpired: false, dbManagementId: 42, lastUsedAt: "used" },
      { isActive: true, isExpired: false, dbManagementId: 99, lastUsedAt: "used" },
      { isActive: true, isExpired: false, dbManagementId: 42 },
    ], [42])).toEqual({ activeKeyCount: 1, hasObservedAgentRequest: false });
  });

  it("recognizes a current registered key with an observed request", () => {
    expect(resolveFirstRunKeyState([
      { isActive: true, isExpired: false, dbManagementId: 42, lastUsedAt: "used" },
    ], [42])).toEqual({ activeKeyCount: 1, hasObservedAgentRequest: true });
  });
});
