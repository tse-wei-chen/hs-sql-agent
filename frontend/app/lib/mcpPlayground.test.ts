import { describe, expect, it, vi } from "vitest";
import { McpPlaygroundClient, parsePlaygroundArguments } from "./mcpPlayground";

const json = (id: number, result: unknown, headers: Record<string, string> = {}) =>
  new Response(JSON.stringify({ jsonrpc: "2.0", id, result }), {
    headers: { "Content-Type": "application/json", ...headers },
  });
const initialized = () => json(1, { protocolVersion: "2025-03-26", capabilities: { tools: {} } }, { "Mcp-Session-Id": "session-test" });
const tool = { name: "get_schemas", inputSchema: { type: "object" } };

describe("MCP playground transport", () => {
  it("initializes the real same-origin MCP endpoint and lists only server-returned tools", async () => {
    const transport = vi.fn<typeof fetch>()
      .mockResolvedValueOnce(initialized())
      .mockResolvedValueOnce(new Response(null, { status: 202 }))
      .mockResolvedValueOnce(json(2, { tools: [tool] }));
    const client = new McpPlaygroundClient("test-key", transport);
    expect(await client.connect()).toEqual([tool]);
    const requests = transport.mock.calls;
    expect(requests.map(([url]) => url)).toEqual(["/mcp", "/mcp", "/mcp"]);
    expect(requests.map(([, options]) => JSON.parse(String(options?.body)).method)).toEqual(["initialize", "notifications/initialized", "tools/list"]);
    for (const [, options] of requests) {
      const headers = new Headers(options?.headers);
      expect(headers.get("X-MCP-Server-Key")).toBe("test-key");
      expect(headers.has("Authorization")).toBe(false);
      expect(options?.redirect).toBe("error");
      expect(options?.credentials).toBe("omit");
    }
    expect(new Headers(requests[2]?.[1]?.headers).get("Mcp-Session-Id")).toBe("session-test");
    expect(new Headers(requests[2]?.[1]?.headers).get("MCP-Protocol-Version")).toBe("2025-03-26");
  });

  it("uses the negotiated session for calls and preserves MCP tool errors", async () => {
    const result = { content: [{ type: "text", text: "denied" }], isError: true };
    const transport = vi.fn<typeof fetch>().mockResolvedValueOnce(initialized())
      .mockResolvedValueOnce(new Response(null, { status: 202 }))
      .mockResolvedValueOnce(json(2, { tools: [tool] }))
      .mockResolvedValueOnce(json(3, result));
    const client = new McpPlaygroundClient("key", transport);
    await client.connect();
    expect(await client.call("get_schemas", {})).toEqual(result);
    expect(JSON.parse(String(transport.mock.calls[3]?.[1]?.body))).toEqual({ jsonrpc: "2.0", id: 3, method: "tools/call", params: { name: "get_schemas", arguments: {} } });
    await expect(client.call("unlisted", {})).rejects.toThrow();
    expect(transport).toHaveBeenCalledTimes(4);
  });

  it("handles SSE response envelopes and paginated tool discovery", async () => {
    const transport = vi.fn<typeof fetch>().mockResolvedValueOnce(initialized())
      .mockResolvedValueOnce(new Response(null, { status: 202 }))
      .mockResolvedValueOnce(new Response('event: message\r\ndata: {"jsonrpc":"2.0","id":2,"result":{"tools":[{"name":"first"}],"nextCursor":"next"}}\r\n\r\n', { headers: { "Content-Type": "text/event-stream" } }))
      .mockResolvedValueOnce(json(3, { tools: [{ name: "second" }] }));
    expect((await new McpPlaygroundClient("key", transport).connect()).map(t => t.name)).toEqual(["first", "second"]);
    expect(JSON.parse(String(transport.mock.calls[3]?.[1]?.body)).params).toEqual({ cursor: "next" });
  });

  it("fails closed on rejected authentication and mismatched RPC responses", async () => {
    const auth = vi.fn<typeof fetch>().mockResolvedValueOnce(new Response(null, { status: 401 }));
    await expect(new McpPlaygroundClient("key", auth).connect()).rejects.toThrow("401");
    expect(auth).toHaveBeenCalledTimes(1);
    const mismatch = vi.fn<typeof fetch>().mockResolvedValueOnce(json(99, {}));
    await expect(new McpPlaygroundClient("key", mismatch).connect()).rejects.toThrow();
  });

  it("accepts only JSON object arguments without silently coercing them", () => {
    expect(parsePlaygroundArguments('{"sql":"SELECT 1","flag":false}')).toEqual({ sql: "SELECT 1", flag: false });
    for (const value of ["null", "[]", "1", "{"]) expect(() => parsePlaygroundArguments(value)).toThrow();
  });
});
