<script setup lang="ts">
import { computed, onBeforeUnmount, ref } from "vue";
import { mountedPath } from "@/lib/mountPath";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { describeDmlOutcome } from "@/lib/safeDmlPresentation";
import { McpPlaygroundClient, parsePlaygroundArguments, type PlaygroundTool } from "@/lib/mcpPlayground";

definePageMeta({
  layout: "default",
  permission: "/runtime/mcp-keys.view",
});

const key = ref("");
const tools = ref<PlaygroundTool[]>([]);
const selected = ref("");
const args = ref("{}");
const result = ref("");
const error = ref("");
const busy = ref(false);
const connected = ref(false);
const elapsed = ref<number | null>(null);
const toolError = ref(false);
const dmlOutcome = ref<ReturnType<typeof describeDmlOutcome> | null>(null);
const { $can } = useNuxtApp();
const origin = window.location.origin;
const endpoint = mountedPath("/mcp");
let client: McpPlaygroundClient | null = null;
const selectedTool = computed(() => tools.value.find(tool => tool.name === selected.value));

const disconnect = () => {
  client?.disconnect();
  client = null;
  key.value = "";
  connected.value = false;
  busy.value = false;
  tools.value = [];
  selected.value = "";
  args.value = "{}";
  result.value = "";
  error.value = "";
  elapsed.value = null;
  toolError.value = false;
  dmlOutcome.value = null;
};

const connect = async () => {
  if (busy.value || connected.value) return;
  busy.value = true;
  error.value = "";
  try {
    const connection = new McpPlaygroundClient(key.value, fetch, endpoint);
    key.value = "";
    client = connection;
    const discovered = await connection.connect();
    if (client !== connection) return;
    tools.value = discovered;
    connected.value = true;
  } catch (cause) {
    disconnect();
    error.value = cause instanceof Error ? cause.message : "MCP connection failed.";
  } finally {
    busy.value = false;
  }
};

const selectTool = () => {
  args.value = "{}";
  result.value = "";
  error.value = "";
  elapsed.value = null;
  toolError.value = false;
  dmlOutcome.value = null;
};

const callTool = async () => {
  const connection = client;
  if (!connection || !selectedTool.value || busy.value) return;
  const toolName = selectedTool.value.name;
  const isDml = toolName === "execute_dml_sql";
  let parameters: Record<string, unknown>;
  try {
    parameters = parsePlaygroundArguments(args.value);
  } catch {
    error.value = "Enter valid JSON object arguments.";
    return;
  }
  if (!confirm("Call this tool against the real database using this MCP key? Tools may modify data if permitted by the runtime. This is not a dry run.")) return;
  busy.value = true;
  result.value = "";
  error.value = "";
  toolError.value = false;
  dmlOutcome.value = null;
  elapsed.value = null;
  const started = performance.now();
  try {
    const response = await connection.call(toolName, parameters);
    if (client !== connection) return;
    if (isDml) dmlOutcome.value = describeDmlOutcome(undefined);
    if (response !== null && typeof response === "object") {
      const envelope = response as Record<string, unknown>;
      const content = envelope.structuredContent;
      if (isDml && envelope.isError !== true) dmlOutcome.value = describeDmlOutcome(content);
      toolError.value = envelope.isError === true || (content !== null && typeof content === "object" && "success" in content && content.success === false);
    }
    result.value = JSON.stringify(response, null, 2) ?? "null";
  } catch (cause) {
    if (client !== connection) return;
    error.value = cause instanceof Error ? cause.message : "MCP tool call failed.";
    if (isDml) dmlOutcome.value = describeDmlOutcome(undefined);
  } finally {
    if (client === connection) {
      elapsed.value = Math.round(performance.now() - started);
      busy.value = false;
    }
  }
};

onBeforeUnmount(disconnect);
</script>

<template>
  <div class="space-y-6">
    <Card>
      <CardHeader>
        <CardTitle>MCP Playground</CardTitle>
        <CardDescription>Connect with a real MCP key, discover its tools and send an explicit tool call through the same runtime as an external MCP client.</CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <p class="text-sm">Endpoint: <code class="font-mono">{{ endpoint }}</code> · Browser origin: <code class="font-mono">{{ origin }}</code></p>
        <p class="text-sm text-muted-foreground">Use a saved plaintext MCP key. The key is kept in memory by this client, not persisted by the application. Disconnect clears local state; it does not revoke the key or terminate the server session. The browser origin must be permitted by the key's existing origin policy. No admin JWT is used for MCP requests.</p>
        <form v-if="!connected" class="flex flex-wrap items-end gap-2" @submit.prevent="connect">
          <label class="grid flex-1 gap-2 text-sm">MCP access key
            <Input v-model="key" type="password" autocomplete="off" :disabled="busy" placeholder="Paste MCP key" />
          </label>
          <Button type="submit" :disabled="busy || !key.trim()">{{ busy ? "Connecting..." : "Connect and list tools" }}</Button>
        </form>
        <div v-else class="flex flex-wrap items-center justify-between gap-2">
          <p role="status" class="text-sm font-medium text-emerald-700">Connected · {{ tools.length }} tool(s) returned by MCP</p>
          <Button variant="outline" :disabled="busy" @click="disconnect">Disconnect</Button>
        </div>
        <p v-if="error" role="alert" class="rounded-md border border-destructive/40 p-3 text-sm text-destructive">{{ error }}</p>
        <p v-if="!connected && error" class="text-xs text-muted-foreground">401: check the key and expiry. 403: check the exact allowed browser origin. 429: respect the rate limit. The playground never changes key permissions automatically.</p>
        <Button variant="outline" as-child><NuxtLink to="/runtime/mcp-keys">Manage MCP keys</NuxtLink></Button>
      </CardContent>
    </Card>
    <template v-if="connected">
      <Card>
        <CardHeader>
          <CardTitle>Discovered tools</CardTitle>
          <CardDescription>Only tools returned by this authenticated MCP session are shown. Discovery alone does not prove that a particular call is authorized.</CardDescription>
        </CardHeader>
        <CardContent class="space-y-4">
          <p v-if="!tools.length" class="text-sm text-muted-foreground">No tools returned for this session.</p>
          <label v-else class="grid gap-2 text-sm">
            Tool
            <select v-model="selected" :disabled="busy" class="h-10 rounded-md border bg-background px-3" @change="selectTool">
              <option value="">Select a tool</option>
              <option v-for="tool in tools" :key="tool.name" :value="tool.name">{{ tool.name }}</option>
            </select>
          </label>
          <template v-if="selectedTool">
            <p class="text-sm">{{ selectedTool.description }}</p>
            <details open><summary class="cursor-pointer text-sm font-medium">Server input schema</summary>
              <pre class="max-h-64 overflow-auto rounded-md border p-3 text-xs whitespace-pre-wrap">{{ JSON.stringify(selectedTool.inputSchema ?? {}, null, 2) }}</pre>
            </details>
            <label class="grid gap-2 text-sm">JSON arguments
              <Textarea v-model="args" rows="7" class="font-mono" :disabled="busy" />
              <span class="text-xs text-muted-foreground">JSON numbers are parsed as JavaScript numbers. Do not use this preview for exact large integers or high-precision decimals; use string values only when supported by the tool schema.</span>
            </label>
            <p class="rounded-md border border-amber-300 p-3 text-sm">Calls use the actual runtime and can have real effects. This minimal client does not support server-side elicitation or automatically approve operations. A timeout or disconnected response does not prove that a call did not execute.</p>
            <Button :disabled="busy" @click="callTool">{{ busy ? "Calling..." : "Call tool" }}</Button>
          </template>
        </CardContent>
      </Card>
      <Card v-if="result || elapsed !== null">
        <CardHeader>
          <CardTitle>{{ dmlOutcome?.label || (error ? "Request failed" : toolError ? "MCP tool reported an error" : "MCP response") }}</CardTitle>
          <CardDescription v-if="elapsed !== null">{{ elapsed }} ms · Includes request and response handling</CardDescription>
        </CardHeader>
        <CardContent class="space-y-4">
          <div v-if="dmlOutcome" class="space-y-3 rounded-md border p-4 text-sm" :class="dmlOutcome.kind === 'committed' ? 'border-emerald-500/50' : 'border-amber-500/50'">
            <p class="font-medium">{{ dmlOutcome.detail }}</p>
            <dl class="grid gap-3 sm:grid-cols-2">
              <div><dt class="text-muted-foreground">Approval decision</dt><dd>{{ dmlOutcome.approvalDecision ?? "Not reported" }}</dd></div>
              <div><dt class="text-muted-foreground">Statements</dt><dd>{{ dmlOutcome.statementCount ?? "Not reported" }}</dd></div>
              <div><dt class="text-muted-foreground">{{ dmlOutcome.countLabel }}</dt><dd>{{ dmlOutcome.affectedRows ?? "Not reported" }}</dd></div>
              <div><dt class="text-muted-foreground">Approval wait</dt><dd>{{ dmlOutcome.approvalWaitDurationMs === null ? "Not reported" : dmlOutcome.approvalWaitDurationMs + " ms" }}</dd></div>
              <div v-if="dmlOutcome.requestId" class="sm:col-span-2 break-all"><dt class="text-muted-foreground">Approval Request ID</dt><dd class="font-mono text-xs">{{ dmlOutcome.requestId }}</dd></div>
              <div v-if="dmlOutcome.externalReference" class="sm:col-span-2 break-all"><dt class="text-muted-foreground">External approval reference</dt><dd>{{ dmlOutcome.externalReference }}</dd></div>
            </dl>
            <p v-if="dmlOutcome.errorCode" class="break-all text-xs">{{ dmlOutcome.errorStage }} · {{ dmlOutcome.errorCode }}</p>
            <p v-if="dmlOutcome.message" class="break-words">{{ dmlOutcome.message }}</p>
            <Button v-if="dmlOutcome.kind === 'unknown' && dmlOutcome.requestId && $can('/runtime/security.edit')" variant="outline" as-child>
              <NuxtLink :to="{ path: '/runtime/dml-reconciliation', query: { requestId: dmlOutcome.requestId } }">Find approval in reconciliation</NuxtLink>
            </Button>
            <p v-if="dmlOutcome.kind === 'unknown'" class="text-xs text-muted-foreground">Reconciliation is an operator investigation, not a retry or approval action. Not finding a request does not prove rollback.</p>
          </div>
          <p v-else class="text-xs text-muted-foreground">Inspect the actual returned content. For custom tools, a response is not confirmation of a transaction commit; an error or missing response is not proof that a mutation had no effect.</p>
          <pre v-if="result" class="max-h-96 overflow-auto rounded-md border p-3 text-xs whitespace-pre-wrap">{{ result }}</pre>
          <p v-else class="text-sm text-muted-foreground">No successful response was received. Check the request error above.</p>
        </CardContent>
      </Card>
    </template>
  </div>
</template>
