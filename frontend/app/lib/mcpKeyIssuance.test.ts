import { describe, expect, it } from "vitest";
import {
  createInitialMcpKeyDetail,
  formatAllowedToolsLabel,
  resolveMcpKeyExpiry,
  serializeTableWhitelist,
  createMcpOnboardingSnippets,
  allowedToolsRequireElicitation,
  resolveDefaultAllowedTools,
  resolveMcpAccessPosture,
  resolveInitialDatabaseSelection,
} from "./mcpKeyIssuance";

const catalog = [
  { name: "get_schemas", defaultSelected: true },
  { name: "get_tables", defaultSelected: true },
  { name: "get_columns", defaultSelected: true },
  { name: "execute_query_sql", defaultSelected: true },
  { name: "execute_dml_sql", defaultSelected: false },
  { name: "execute_ddl_sql", defaultSelected: false },
] as const;

describe("MCP key issuance helpers", () => {
  it.each([
    [1, "2026-07-31T12:00:00.000Z"],
    [7, "2026-08-06T12:00:00.000Z"],
    [30, "2026-08-29T12:00:00.000Z"],
  ] as const)("converts a %i-day expiry into a future timestamp", (days, expected) => {
    const now = new Date("2026-07-30T12:00:00.000Z");

    expect(resolveMcpKeyExpiry(days, "", now)).toBe(expected);
  });

  it("preserves never mode and converts a local custom time to UTC", () => {
    expect(resolveMcpKeyExpiry(null, "")).toBeNull();
    const localDateTime = "2026-08-01T09:30";
    expect(resolveMcpKeyExpiry("custom", localDateTime)).toBe(
      new Date(localDateTime).toISOString(),
    );
  });

  it("rejects missing or invalid custom expiry values", () => {
    expect(() => resolveMcpKeyExpiry("custom", "")).toThrow(
      "Select a custom expiration",
    );
    expect(() => resolveMcpKeyExpiry("custom", "invalid")).toThrow(
      "Enter a valid custom expiration",
    );
  });

  it("rejects an enabled whitelist with no selected tables", () => {
    expect(() => serializeTableWhitelist(true, [])).toThrow(
      "Select at least one table",
    );
  });

  it("keeps a disabled whitelist unrestricted and serializes selected tables", () => {
    expect(serializeTableWhitelist(false, [])).toBeNull();
    expect(
      serializeTableWhitelist(true, ["public.users", "sales.orders"]),
    ).toBe("public.users,sales.orders");
  });

  it("describes the actual allowed-tools selection", () => {
    expect(formatAllowedToolsLabel([])).toBe("Select at least one tool");
    expect(formatAllowedToolsLabel([], true)).toBe("Legacy unrestricted (existing key)");
    expect(formatAllowedToolsLabel(["get_tables", "execute_query_sql"])).toBe(
      "2 tools selected",
    );
  });

  it("derives four safe defaults and leaves DML and DDL opt-in", () => {
    const defaults = resolveDefaultAllowedTools(catalog);

    expect(defaults).toEqual([
      "get_schemas",
      "get_tables",
      "get_columns",
      "execute_query_sql",
    ]);
    expect(defaults).not.toContain("execute_dml_sql");
    expect(defaults).not.toContain("execute_ddl_sql");
  });

  it("creates independent default array values for each form reset", () => {
    const defaults = resolveDefaultAllowedTools(catalog);
    const first = createInitialMcpKeyDetail(defaults);
    first.allowedTools.push("execute_dml_sql");
    first.tableWhitelist.push("public.users");

    const second = createInitialMcpKeyDetail(defaults);
    expect(second.allowedTools).toEqual(defaults);
    expect(second.allowedTools).not.toContain("execute_dml_sql");
    expect(second.allowedTools).not.toContain("execute_ddl_sql");
    expect(second.tableWhitelist).toEqual([]);
    expect(second.allowedTools).not.toBe(first.allowedTools);
    expect(second.tableWhitelist).not.toBe(first.tableWhitelist);
  });

  it("classifies the default key posture as read/query only", () => {
    const posture = resolveMcpAccessPosture(
      resolveDefaultAllowedTools(catalog),
      ["execute_dml_sql"],
      false,
    );

    expect(posture).toEqual({
      level: "read-query",
      title: "Read/query only",
      description: "4 read/query tools selected.",
      dataScope: "All tables",
    });
  });

  it("surfaces explicit DML and table-restricted posture", () => {
    const posture = resolveMcpAccessPosture(
      ["execute_query_sql", "EXECUTE_DML_SQL"],
      ["execute_dml_sql"],
      true,
      2,
    );

    expect(posture.level).toBe("dml-enabled");
    expect(posture.title).toBe("DML enabled");
    expect(posture.description).toContain("configured approval");
    expect(posture.dataScope).toBe("2 tables");
  });

  it("classifies DDL separately and requires independent approval even with a tool grant", () => {
    const posture = resolveMcpAccessPosture(
      ["execute_query_sql", "EXECUTE_DDL_SQL"],
      ["execute_dml_sql"],
      true,
      2,
      0,
      false,
      ["execute_ddl_sql"],
    );
    expect(posture.level).toBe("ddl-enabled");
    expect(posture.title).toBe("DDL enabled");
    expect(posture.description).toContain("separate DDL approval");
    expect(posture.description).toContain("Host enablement");
    expect(posture.dataScope).toBe("2 tables");
  });

  it("never disguises simultaneous DML and DDL grants as read-only", () => {
    const posture = resolveMcpAccessPosture(
      ["execute_query_sql", "execute_dml_sql", "execute_ddl_sql"],
      ["execute_dml_sql"],
      false,
      0,
      0,
      false,
      ["execute_ddl_sql"],
    );
    expect(posture.level).toBe("dml-ddl-enabled");
    expect(posture.title).toBe("DML & DDL enabled");
    expect(posture.description).toContain("separate approval flows");
  });

  it("never treats new key forms with empty selection as unrestricted", () => {
    const posture = resolveMcpAccessPosture([], ["execute_dml_sql"], true, 1);

    expect(posture.level).toBe("review");
    expect(posture.title).toBe("Select allowed tools");
    expect(posture.description).toContain("cannot create unrestricted");
    expect(posture.dataScope).toBe("1 table");
  });

  it("identifies historical unrestricted keys without granting new ones implicit wildcard", () => {
    const legacy = resolveMcpAccessPosture([], ["execute_dml_sql"], true, 1, 0, true);
    expect(legacy.level).toBe("unrestricted");
    expect(legacy.description).toContain("including DML");
    expect(legacy.description).toContain("explicit execute_ddl_sql grant");
  });

  it("flags saved tools that are no longer classifiable by the published catalog", () => {
    const posture = resolveMcpAccessPosture(
      ["execute_query_sql", "retired_custom_tool"],
      ["execute_dml_sql"],
      false,
      0,
      1,
    );

    expect(posture.level).toBe("review");
    expect(posture.title).toBe("Review tool scope");
    expect(posture.description).toContain("not in the current published catalog");
    expect(posture.dataScope).toBe("All tables");
  });

  it("builds direct Streamable HTTP snippets with the MCP server key header", () => {
    const snippets = createMcpOnboardingSnippets("https://sql.example.com/mcp", "secret-key");
    expect(JSON.parse(snippets.cursor).mcpServers["hs-sql-agent"]).toEqual({
      type: "http",
      url: "https://sql.example.com/mcp",
      headers: { "X-MCP-Server-Key": "secret-key" },
    });
    expect(JSON.parse(snippets.claudeDesktop).mcpServers["hs-sql-agent"]).toEqual({
      url: "https://sql.example.com/mcp",
      headers: { "X-MCP-Server-Key": "secret-key" },
    });
    expect(JSON.parse(snippets.vscode).servers["hs-sql-agent"]).toEqual({
      type: "http",
      url: "https://sql.example.com/mcp",
      headers: { "X-MCP-Server-Key": "secret-key" },
    });
    expect(JSON.parse(snippets.genericHttp)).toEqual({
      type: "streamable-http",
      url: "https://sql.example.com/mcp",
      headers: { "X-MCP-Server-Key": "secret-key" },
    });
  });

  it("requires Elicitation for unrestricted or selected DML tools", () => {
    const dmlTools = ["execute_dml_sql", "archive_customer"];
    expect(allowedToolsRequireElicitation([], dmlTools)).toBe(false);
    expect(allowedToolsRequireElicitation([], dmlTools, true)).toBe(true);
    expect(allowedToolsRequireElicitation(["execute_dml_sql"], dmlTools)).toBe(true);
    expect(allowedToolsRequireElicitation(["EXECUTE_DML_SQL"], dmlTools)).toBe(true);
    expect(allowedToolsRequireElicitation(["archive_customer"], dmlTools)).toBe(true);
    expect(allowedToolsRequireElicitation(["execute_query_sql"], dmlTools)).toBe(false);
    expect(allowedToolsRequireElicitation(["execute_ddl_sql"], dmlTools)).toBe(false);
  });
});
describe("key issuance database context", () => {
  it("accepts an explicit registered database", () => {
    expect(resolveInitialDatabaseSelection("42", [7, 42])).toBe(42);
  });

  it("preselects the sole database only when no explicit context exists", () => {
    expect(resolveInitialDatabaseSelection(undefined, [42])).toBe(42);
    expect(resolveInitialDatabaseSelection(undefined, [7, 42])).toBeNull();
  });

  it("does not silently substitute another target for an invalid or stale explicit context", () => {
    expect(resolveInitialDatabaseSelection("99", [42])).toBeNull();
    expect(resolveInitialDatabaseSelection(["42", "7"], [42])).toBeNull();
    expect(resolveInitialDatabaseSelection("4.2e1", [42])).toBeNull();
  });
});
