export interface PlaygroundTool {
  name: string;
  description?: string;
  inputSchema?: Record<string, unknown>;
}

type JsonObject = Record<string, unknown>;

function isObject(value: unknown): value is JsonObject {
  return value !== null && typeof value === "object" && !Array.isArray(value);
}

export function parsePlaygroundArguments(text: string): JsonObject {
  const value: unknown = JSON.parse(text);
  if (!isObject(value)) throw new Error("Tool arguments must be a JSON object.");
  return value;
}

function unwrapResponse(value: unknown, id: number): unknown {
  if (!isObject(value) || value.jsonrpc !== "2.0" || value.id !== id) {
    throw new Error("Unexpected MCP response ID or envelope.");
  }
  if (isObject(value.error)) {
    throw new Error(`MCP RPC error ${String(value.error.code)}: ${String(value.error.message)}`);
  }
  if (!Object.hasOwn(value, "result")) throw new Error("MCP response has no result.");
  return value.result;
}

const supportedVersions = new Set(["2025-03-26", "2025-06-18", "2025-11-25"]);
const maxResponseChars = 4 * 1024 * 1024;

// POST responses can be JSON or SSE. Read until the matching response, not until
// the server closes the stream. This client advertises no server-request capabilities.
async function readResponse(response: Response, id: number): Promise<unknown> {
  const contentType = response.headers.get("Content-Type")?.toLowerCase() ?? "";
  if (!contentType.includes("text/event-stream") && !contentType.includes("application/json")) {
    throw new Error("Unexpected MCP response content type.");
  }
  if (!response.body) throw new Error("MCP response body is missing.");
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  let size = 0;
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (value) {
        size += value.byteLength;
        if (size > maxResponseChars) throw new Error("MCP response exceeds the playground preview limit.");
        buffer += decoder.decode(value, { stream: true });
      }
      if (done) buffer += decoder.decode();
      if (contentType.includes("text/event-stream")) {
        let separator: RegExpExecArray | null;
        while ((separator = /\r?\n\r?\n/.exec(buffer)) !== null) {
          const event = buffer.slice(0, separator.index);
          buffer = buffer.slice(separator.index + separator[0].length);
          const data = event.split(/\r?\n/).filter(line => line.startsWith("data:")).map(line => line.slice(5).replace(/^ /, "")).join("\n");
          if (!data) continue;
          const message: unknown = JSON.parse(data);
          if (isObject(message) && message.id === id && !Object.hasOwn(message, "method")) {
            return unwrapResponse(message, id);
          }
          if (isObject(message) && Object.hasOwn(message, "id") && Object.hasOwn(message, "method")) {
            throw new Error("The server requested an unsupported client capability. No approval was sent.");
          }
        }
      } else if (done) {
        return unwrapResponse(JSON.parse(buffer), id);
      }
      if (done) throw new Error("MCP stream ended before the requested response.");
    }
  } finally {
    void reader.cancel().catch(() => {});
  }
}

export class McpPlaygroundClient {
  private key: string;
  private sessionId: string | null = null;
  private version: string | null = null;
  private nextId = 1;
  private tools: PlaygroundTool[] = [];
  private closed = false;
  private ready = false;
  private active: AbortController | null = null;

  private readonly transport: typeof fetch;

  private readonly endpoint: string;

  constructor(key: string, transport: typeof fetch = fetch, endpoint = "/mcp") {
    if (!/^\/(?:[A-Za-z0-9][A-Za-z0-9_-]*\/)*mcp$/.test(endpoint)) throw new Error("Invalid MCP mount endpoint.");
    this.endpoint = endpoint;
    this.transport = transport;
    this.key = key.trim();
    if (!this.key || this.key.length > 1024) throw new Error("Enter a valid MCP access key.");
  }

  private async post(method: string, params?: JsonObject, notification = false): Promise<unknown> {
    if (this.closed) throw new Error("MCP session is disconnected.");
    if (this.active) throw new Error("Another MCP request is running.");
    const id = notification ? undefined : this.nextId++;
    const headers = new Headers({
      "Content-Type": "application/json",
      Accept: "application/json, text/event-stream",
      "X-MCP-Server-Key": this.key,
    });
    if (this.sessionId) headers.set("Mcp-Session-Id", this.sessionId);
    if (this.version) headers.set("MCP-Protocol-Version", this.version);
    const abort = new AbortController();
    this.active = abort;
    const timer = setTimeout(() => abort.abort(), 60_000);
    try {
      const response = await this.transport(this.endpoint, {
        method: "POST", headers, credentials: "omit", redirect: "error", cache: "no-store",
        signal: abort.signal,
        body: JSON.stringify({ jsonrpc: "2.0", id, method, params }),
      });
      if (!response.ok) {
        void response.body?.cancel().catch(() => {});
        throw new Error(`MCP HTTP ${response.status}.`);
      }
      if (method === "initialize") this.sessionId = response.headers.get("Mcp-Session-Id");
      if (notification) {
        void response.body?.cancel().catch(() => {});
        return;
      }
      return await readResponse(response, id!);
    } finally {
      clearTimeout(timer);
      this.active = null;
    }
  }

  async connect(): Promise<PlaygroundTool[]> {
    if (this.ready || this.nextId !== 1) throw new Error("Create a fresh MCP connection.");
    const result = await this.post("initialize", {
      protocolVersion: "2025-03-26",
      capabilities: {},
      clientInfo: { name: "hs-sql-agent-playground", version: "1.0.0" },
    });
    if (!isObject(result) || typeof result.protocolVersion !== "string" || !supportedVersions.has(result.protocolVersion)) {
      throw new Error("Unsupported MCP protocol version.");
    }
    this.version = result.protocolVersion;
    await this.post("notifications/initialized", undefined, true);
    const tools: PlaygroundTool[] = [];
    const seen = new Set<string>();
    let cursor: string | undefined;
    do {
      const page = await this.post("tools/list", cursor === undefined ? undefined : { cursor });
      if (!isObject(page) || !Array.isArray(page.tools)) throw new Error("Invalid MCP tools/list response.");
      for (const tool of page.tools) {
        if (!isObject(tool) || typeof tool.name !== "string") throw new Error("Invalid MCP tool descriptor.");
        tools.push({
          name: tool.name,
          ...(typeof tool.description === "string" ? { description: tool.description } : {}),
          ...(isObject(tool.inputSchema) ? { inputSchema: tool.inputSchema } : {}),
        });
      }
      if (tools.length > 1000) throw new Error("Too many MCP tools for the playground.");
      if (page.nextCursor !== undefined && typeof page.nextCursor !== "string") throw new Error("Invalid MCP pagination cursor.");
      cursor = page.nextCursor;
      if (cursor !== undefined) {
        if (seen.has(cursor) || seen.size >= 50) throw new Error("MCP pagination limit reached.");
        seen.add(cursor);
      }
    } while (cursor !== undefined);
    this.tools = tools;
    this.ready = true;
    return tools.slice();
  }

  async call(name: string, args: JsonObject): Promise<unknown> {
    if (!this.ready || !this.tools.some(tool => tool.name === name)) throw new Error("Select a tool returned by this MCP session.");
    return this.post("tools/call", { name, arguments: args });
  }

  disconnect(): void {
    this.closed = true;
    this.ready = false;
    this.active?.abort();
    this.key = "";
    this.sessionId = null;
    this.version = null;
    this.tools = [];
  }
}
