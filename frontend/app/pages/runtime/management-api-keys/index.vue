<script setup lang="ts">
import { computed, onMounted, onBeforeUnmount, ref, watch } from "vue";
import { toast } from "vue-sonner";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Card, CardHeader, CardTitle, CardDescription, CardContent } from "@/components/ui/card";
import {
  issueManagementApiKey, listManagementApiKeys, listManagementKeyPermissions,
  revokeManagementApiKey, rotateManagementApiKey,
  type ManagementApiKey, type IssuedManagementApiKey
} from "@/api/management-api-keys";

definePageMeta({ layout: "default", permission: "/runtime/security.edit" });

const keys = ref<ManagementApiKey[]>([]);
const catalog = ref<string[]>([]);
const selected = ref<string[]>([]);
const globalAccess = ref(false);
const databaseIds = ref("");
const delegationEnabled = ref(false);
const delegationTools = ref<string[]>([]);
const delegationTables = ref("");
const delegationPermits = ref("60");
const delegationWindow = ref("60");
const delegationCatalog = ["get_schemas", "get_tables", "get_columns", "execute_query_sql"];
const isDelegation = (grant: string) => grant === "/runtime/mcp-keys.create" || grant === "/runtime/mcp-keys.edit";
const selectableGrants = computed(() => catalog.value.filter(grant =>
  isDelegation(grant) ? !globalAccess.value && delegationEnabled.value :
  globalAccess.value || grant === "/runtime/db-management.view" ||
  grant === "/runtime/db-management/semantic.view" ||
  grant === "/runtime/custom-tools.view" || grant === "/runtime/custom-tools.edit"));
watch([globalAccess, delegationEnabled], () => {
  if (globalAccess.value) delegationEnabled.value = false;
  selected.value = selected.value.filter(grant => selectableGrants.value.includes(grant));
});
const name = ref("");
const expiry = ref(new Date(Date.now() + 90 * 24 * 60 * 60 * 1000).toISOString().slice(0, 16));
const plaintext = ref("");
const busy = ref(false);
const error = ref("");

const load = async () => {
  error.value = "";
  try {
    const [items, permissions] = await Promise.all([
      listManagementApiKeys(), listManagementKeyPermissions()
    ]);
    keys.value = items;
    catalog.value = permissions;
  } catch {
    error.value = "Unable to load Management API Keys. Check your security edit permission.";
  }
};

const reveal = (result: IssuedManagementApiKey) => {
  plaintext.value = result.plaintextKey;
  toast.success("Copy the secret now. It cannot be retrieved later.");
};

const issue = async () => {
  if (!name.value.trim() || !selected.value.length) return;
  const ids = globalAccess.value ? [] : databaseIds.value.split(",").map(id => Number(id.trim()));
  if (!globalAccess.value && (ids.length > 100 || ids.some(id => !Number.isInteger(id) || id <= 0 || id > 2147483647))) {
    toast.error("Enter 1–100 valid database IDs separated by commas.");
    return;
  }
  const hasDelegation = !globalAccess.value && delegationEnabled.value && selected.value.some(isDelegation);
  const tables = delegationTables.value.split(",").map(table => table.trim()).filter(Boolean);
  const permitLimit = Number(delegationPermits.value);
  const windowSeconds = Number(delegationWindow.value);
  if (hasDelegation && (!delegationTools.value.length || !tables.length || tables.length > 100 ||
      !Number.isInteger(permitLimit) || permitLimit < 1 || permitLimit > 1000000 ||
      !Number.isInteger(windowSeconds) || windowSeconds < 1 || windowSeconds > 86400)) {
    toast.error("Select explicit tools, tables and a valid rate limit.");
    return;
  }
  busy.value = true;
  plaintext.value = "";
  try {
    const result = await issueManagementApiKey({
      name: name.value.trim(),
      expiresAt: new Date(expiry.value + "Z").toISOString(),
      permissions: selected.value,
      globalAccess: globalAccess.value,
      databaseIds: ids,
      mcpDelegation: hasDelegation ? { tools: delegationTools.value, tables, permitLimit, windowSeconds } : undefined
    });
    reveal(result);
    name.value = "";
    await load();
  } catch (e: any) {
    toast.error(e?.response?.data?.error || "Unable to issue key.");
  } finally { busy.value = false; }
};

const rotate = async (item: ManagementApiKey) => {
  if (!confirm(`Rotate "${item.name}"? The existing key will be revoked immediately.`)) return;
  busy.value = true;
  plaintext.value = "";
  try {
    reveal(await rotateManagementApiKey(item.id));
    await load();
  } catch { toast.error("Unable to rotate key."); }
  finally { busy.value = false; }
};

const revoke = async (item: ManagementApiKey) => {
  if (!confirm(`Revoke "${item.name}"? This cannot be undone.`)) return;
  busy.value = true;
  try {
    await revokeManagementApiKey(item.id);
    await load();
    toast.success("Management API Key revoked.");
  } catch { toast.error("Unable to revoke key."); }
  finally { busy.value = false; }
};

const copy = async () => {
  try { await navigator.clipboard.writeText(plaintext.value); toast.success("Secret copied."); }
  catch { toast.error("Copy failed. Select and copy the secret manually."); }
};

const active = (key: ManagementApiKey) =>
  !key.revokedAt && new Date(key.expiresAt).getTime() > Date.now();
const formatDate = (s: string | null) => s ? new Date(s).toLocaleString() : "Never";

onMounted(load);
onBeforeUnmount(() => { plaintext.value = ""; });
</script>

<template>
  <div class="space-y-5">
    <div>
      <h1 class="text-2xl font-semibold">Management API Keys</h1>
      <p class="text-sm text-muted-foreground">
        Authorize backend services to call selected /api administration endpoints.
        These keys are never valid for /mcp and cannot manage user accounts or other Management API Keys.
      </p>
    </div>

    <Card v-if="plaintext">
      <CardHeader>
        <CardTitle>New secret — shown only once</CardTitle>
        <CardDescription>Store this key in your backend secret manager, not a browser or repository.</CardDescription>
      </CardHeader>
      <CardContent class="space-y-3">
        <div class="break-all rounded-md border p-3 font-mono text-xs select-all">{{ plaintext }}</div>
        <div class="flex gap-2">
          <Button @click="copy">Copy secret</Button>
          <Button variant="outline" @click="plaintext = ''">Hide secret</Button>
        </div>
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <CardTitle>Issue Management API Key</CardTitle>
        <CardDescription>Permissions must be explicitly selected; no implicit administrator access.</CardDescription>
      </CardHeader>
      <CardContent class="space-y-4">
        <div class="grid gap-3 sm:grid-cols-2">
          <label class="space-y-1 text-sm">Integration name
            <Input v-model="name" maxlength="100" placeholder="SaaS provisioning backend" />
          </label>
          <label class="space-y-1 text-sm">Expires (UTC)
            <Input v-model="expiry" type="datetime-local" />
          </label>
        </div>
        <fieldset class="space-y-2">
          <legend class="text-sm font-medium">Resource scope</legend>
          <label class="flex items-center gap-2 text-sm">
            <input v-model="globalAccess" type="checkbox" />
            Explicit global access (all resources within the selected permissions)
          </label>
          <label v-if="!globalAccess" class="space-y-1 text-sm">Allowed database IDs
            <Input v-model="databaseIds" placeholder="1, 4, 9" />
          </label>
          <p class="text-xs text-muted-foreground">Database-scoped keys can read selected metadata and reconcile Custom Tool drafts. MCP key issue, update and immediate rotation require a separate explicit delegation ceiling; global access alone cannot delegate credentials.</p>
        </fieldset>
        <fieldset v-if="!globalAccess" class="space-y-2">
          <legend class="text-sm font-medium">MCP credential delegation</legend>
          <label class="flex items-center gap-2 text-sm">
            <input v-model="delegationEnabled" type="checkbox" /> Allow bounded MCP credential delegation
          </label>
          <div v-if="delegationEnabled" class="space-y-3">
            <p class="text-xs text-muted-foreground">Read-only built-ins only. Child expiry cannot exceed this key. Clone, rebind and grace rotation are denied.</p>
            <label v-for="tool in delegationCatalog" :key="tool" class="flex items-center gap-2 text-sm">
              <input v-model="delegationTools" type="checkbox" :value="tool" /> {{ tool }}
            </label>
            <label class="space-y-1 text-sm">Allowed tables (comma-separated)
              <Input v-model="delegationTables" placeholder="public.orders, public.customers" />
            </label>
            <div class="grid gap-3 sm:grid-cols-2">
              <label class="space-y-1 text-sm">Maximum permits per key
                <Input v-model="delegationPermits" type="number" min="1" max="1000000" />
              </label>
              <label class="space-y-1 text-sm">Fixed window (seconds)
                <Input v-model="delegationWindow" type="number" min="1" max="86400" />
              </label>
            </div>
          </div>
        </fieldset>
        <fieldset class="space-y-2">
          <legend class="text-sm font-medium">Allowed API permissions ({{ selected.length }} selected)</legend>
          <div class="grid gap-2 sm:grid-cols-2 xl:grid-cols-3">
            <label v-for="grant in selectableGrants" :key="grant" class="flex items-center gap-2 rounded-md border p-2 text-xs">
              <input v-model="selected" type="checkbox" :value="grant" />
              <span class="break-all">{{ grant }}</span>
            </label>
          </div>
        </fieldset>
        <Button :disabled="busy || !name.trim() || !selected.length || !expiry" @click="issue">
          Issue key
        </Button>
      </CardContent>
    </Card>

    <Card>
      <CardHeader>
        <CardTitle>Issued keys</CardTitle>
        <CardDescription>Revocation takes effect on the next authenticated request. Rotation revokes the old key immediately.</CardDescription>
      </CardHeader>
      <CardContent class="space-y-2">
        <p v-if="error" role="alert" class="text-sm text-destructive">{{ error }}</p>
        <p v-if="!keys.length" class="text-sm text-muted-foreground">No keys issued yet.</p>
        <div v-for="item in keys" :key="item.id" class="flex flex-wrap items-center justify-between gap-3 rounded-md border p-3">
          <div class="space-y-1">
            <div class="font-medium">{{ item.name }}
              <span class="ml-2 text-xs text-muted-foreground">{{ item.requiresReissue ? "Reissue required" : active(item) ? "Active" : "Inactive" }}</span>
            </div>
            <div class="text-xs text-muted-foreground font-mono">{{ item.keyPrefix }}…</div>
            <p class="text-xs text-muted-foreground">
              Expires {{ formatDate(item.expiresAt) }} · Last used {{ formatDate(item.lastUsedAt) }}
            </p>
            <div class="text-xs text-muted-foreground">{{ item.permissions.join(", ") }}</div>
            <p v-if="item.mcpDelegation" class="text-xs text-muted-foreground">
              Delegation: {{ item.mcpDelegation.tools.join(", ") }} · {{ item.mcpDelegation.tables.join(", ") }} · {{ item.mcpDelegation.permitLimit }}/{{ item.mcpDelegation.windowSeconds }}s per key
            </p>
            <p v-else-if="item.permissions.some(isDelegation)" class="text-xs text-muted-foreground">MCP delegation denied — explicitly reissue a bounded key.</p>
            <p class="text-xs text-muted-foreground">{{ item.requiresReissue ? "Legacy scope — cannot authenticate or rotate" : item.globalAccess ? "Global access" : "Databases: " + item.databaseIds.join(", ") }}</p>
          </div>
          <div class="flex gap-2">
            <Button variant="outline" size="sm" :disabled="busy || !active(item) || item.requiresReissue" @click="rotate(item)">Rotate</Button>
            <Button variant="destructive" size="sm" :disabled="busy || !active(item)" @click="revoke(item)">Revoke</Button>
          </div>
        </div>
      </CardContent>
    </Card>
  </div>
</template>
