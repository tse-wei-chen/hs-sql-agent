<script setup lang="ts">
import { computed, onMounted, ref, watch } from "vue";
import { Button } from "@/components/ui/button";
import {
  Card,
  CardContent,
  CardDescription,
  CardHeader,
  CardTitle,
} from "@/components/ui/card";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Field, FieldGroup, FieldLabel } from "@/components/ui/field";
import { CircleAlert, CircleCheck, KeyRound, CircleQuestionMark } from "@lucide/vue";
import {
  issueMcpKey,
  cloneMcpKey,
  getMcpClientConfig,
  listMcpKeys,
  revokeMcpKey,
  rotateMcpKey,
  testDbConnection,
  updateMcpKey,
  listAvailableMcpTools,
  type AvailableMcpTool,
} from "@/api/runtime";
import { filterDatabaseRecords, parseDatabaseContextId } from "@/lib/databaseContext";
import { Switch } from "@/components/ui/switch";
import {
  listDbManagements,
  getSchemas,
  getTables,
  type DbManagement,
} from "~/api/db-management";
import MultiSelect from "~/components/MultiSelect.vue";
import Transfer from "~/components/Transfer.vue";
import FormField from "@/components/FormField.vue";
import { toast } from "vue-sonner";
import { useForm } from "vee-validate";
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
  type McpAccessPostureLevel,
  type McpKeyDetail,
  type McpKeyRateLimitMode,
} from "@/lib/mcpKeyIssuance";

definePageMeta({
  layout: "default",
  permission: "/runtime/mcp-keys.view",
});

interface McpKeyItem {
  id: number;
  name: string;
  keyPrefix: string;
  isActive: boolean;
  isExpired: boolean;
  isExpiringSoon: boolean;
  expiresAt?: string | null;
  lastUsedAt?: string | null;
  allowedTools?: string | null;
  corsAllowedOrigins?: string | null;
  sqlProvider?: string | null;
  dbManagementId?: number | null;
  dbManagementName?: string | null;
  tableWhitelist?: string | null;
  rateLimitMode: McpKeyRateLimitMode;
  permitLimitOverride?: number | null;
  windowSecondsOverride?: number | null;
  effectivePermitLimit?: number | null;
  effectiveWindowSeconds?: number | null;
  isBootstrapManaged: boolean;
}

const {
  meta,
  values,
  setFieldValue,
  resetForm: resetVeeForm,
  handleSubmit,
} = useForm<{ name: string; dbManagementId: number | null }>({
  initialValues: { name: "", dbManagementId: null },
});

const route = useRoute();
const { $can } = useNuxtApp();
const canIssueKey = computed(() => $can("/runtime/mcp-keys.create"));
const canViewDatabases = computed(() => $can("/runtime/db-management.view"));
const databaseContextUnavailable = ref(false);
const keys = ref<McpKeyItem[]>([]);
const builtInTools = ref<AvailableMcpTool[]>([]);
const availableTools = ref<AvailableMcpTool[]>([]);
const lifecycleTools = ref<AvailableMcpTool[]>([]);
const keyToolCatalogs = ref<Record<number, AvailableMcpTool[]>>({});
const dbManagements = ref<DbManagement[]>([]);
const contextId = computed(() => parseDatabaseContextId(route.query.databaseId));
const contextDatabase = computed(() => dbManagements.value.find(db => db.id === contextId.value));
const visibleKeys = computed(() => filterDatabaseRecords(keys.value, route.query.databaseId));
const loading = ref(false);
const toolCatalogReady = ref(false);
const toolCatalogError = ref("");
const issuing = ref(false);
const testing = ref(false);
const customExpiresAt = ref("");
const detail = ref<McpKeyDetail>(createInitialMcpKeyDetail());
const isWhitelistEnabled = ref(false);
const selectedSchema = ref<string | undefined>(undefined);
const availableSchemas = ref<string[]>([]);
const fetchingSchemas = ref(false);
const availableTables = ref<string[]>([]);
const fetchingTables = ref(false);
const connectionTestResult = ref<{
  success: boolean;
  errorMessage: string;
} | null>(null);
const issuedPlaintextKey = ref("");
const issuedKeyName = ref("");
const mcpEndpoint = ref("");
const lifecycleMode = ref<"edit" | "rotate" | "clone" | null>(null);
const lifecycleKey = ref<McpKeyItem | null>(null);
const lifecycleSaving = ref(false);
const lifecycleName = ref("");
const lifecycleExpiresAt = ref("");
const lifecycleAllowedTools = ref<string[]>([]);
const lifecycleCors = ref("");
const lifecycleDbManagementId = ref<number | null>(null);
const lifecycleTableWhitelist = ref("");
const lifecycleRateLimitMode = ref<McpKeyRateLimitMode>("Inherit");
const lifecyclePermitLimit = ref(120);
const lifecycleWindowSeconds = ref(60);
const gracePeriodMinutes = ref(0);

const expiringSoonKeys = computed(() =>
  visibleKeys.value.filter((key) => key.isExpiringSoon),
);

const builtInToolNames = computed(
  () => new Set(builtInTools.value.map((tool) => tool.name)),
);

const toToolOptions = (tools: AvailableMcpTool[]) =>
  tools.map((tool) => ({
    label: tool.displayName,
    value: tool.name,
    risk: tool.risk,
  }));

const toolOptions = computed(() => toToolOptions(availableTools.value));
const lifecycleToolOptions = computed(() => toToolOptions(lifecycleTools.value));

const selectedToolLabel = computed(() =>
  formatAllowedToolsLabel(detail.value.allowedTools),
);
const lifecycleLegacyUnrestricted = computed(() =>
  lifecycleMode.value === "edit" &&
  !lifecycleKey.value?.allowedTools?.trim() &&
  lifecycleAllowedTools.value.length === 0,
);
const lifecycleSelectedToolLabel = computed(() =>
  formatAllowedToolsLabel(lifecycleAllowedTools.value, lifecycleLegacyUnrestricted.value),
);

const dmlToolNames = computed(
  () => new Set(
    availableTools.value
      .filter((tool) => tool.type === "DML")
      .map((tool) => tool.name),
  ),
);
const lifecycleDmlToolNames = computed(
  () => new Set(
    lifecycleTools.value
      .filter((tool) => tool.type === "DML")
      .map((tool) => tool.name),
  ),
);
const ddlToolNames = computed(
  () => new Set(
    availableTools.value
      .filter((tool) => tool.type === "DDL")
      .map((tool) => tool.name.toLocaleLowerCase()),
  ),
);
const lifecycleDdlToolNames = computed(
  () => new Set(
    lifecycleTools.value
      .filter((tool) => tool.type === "DDL")
      .map((tool) => tool.name.toLocaleLowerCase()),
  ),
);
const issueHasDdl = computed(() =>
  detail.value.allowedTools.some((name) => ddlToolNames.value.has(name.toLocaleLowerCase())),
);
const lifecycleHasDdl = computed(() =>
  lifecycleAllowedTools.value.some((name) => lifecycleDdlToolNames.value.has(name.toLocaleLowerCase())),
);

const issueRequiresElicitation = computed(() =>
  allowedToolsRequireElicitation(detail.value.allowedTools, dmlToolNames.value),
);
const lifecycleRequiresElicitation = computed(() =>
  allowedToolsRequireElicitation(
    lifecycleAllowedTools.value,
    lifecycleDmlToolNames.value,
    lifecycleLegacyUnrestricted.value,
  ),
);

const issueAccessPosture = computed(() =>
  resolveMcpAccessPosture(
    detail.value.allowedTools,
    dmlToolNames.value,
    isWhitelistEnabled.value,
    detail.value.tableWhitelist.length,
    0,
    false,
    ddlToolNames.value,
  ),
);

const lifecycleTableCount = computed(() =>
  lifecycleTableWhitelist.value
    .split(",")
    .map((table) => table.trim())
    .filter(Boolean).length,
);

const lifecycleAccessPosture = computed(() =>
  resolveMcpAccessPosture(
    lifecycleAllowedTools.value,
    lifecycleDmlToolNames.value,
    lifecycleTableCount.value > 0,
    lifecycleTableCount.value,
    0,
    lifecycleLegacyUnrestricted.value,
    lifecycleDdlToolNames.value,
  ),
);

const accessPostureClass = (level: McpAccessPostureLevel) => {
  if (level === "unrestricted") {
    return "border-red-300 bg-red-50 text-red-900 dark:border-red-900 dark:bg-red-950/30 dark:text-red-200";
  }
  if (level === "ddl-enabled" || level === "dml-ddl-enabled") {
    return "border-red-300 bg-red-50 text-red-900 dark:border-red-900 dark:bg-red-950/30 dark:text-red-200";
  }
  if (level === "dml-enabled") {
    return "border-amber-300 bg-amber-50 text-amber-900 dark:border-amber-900 dark:bg-amber-950/30 dark:text-amber-200";
  }
  if (level === "review") {
    return "border-sky-300 bg-sky-50 text-sky-900 dark:border-sky-900 dark:bg-sky-950/30 dark:text-sky-200";
  }
  return "border-emerald-300 bg-emerald-50 text-emerald-900 dark:border-emerald-900 dark:bg-emerald-950/30 dark:text-emerald-200";
};

watch(
  () => detail.value.dbManagementId,
  async (newVal) => {
    detail.value.allowedTools = detail.value.allowedTools.filter((name) =>
      builtInToolNames.value.has(name),
    );
    availableTools.value = builtInTools.value;
    selectedSchema.value = undefined;
    availableTables.value = [];
    detail.value.tableWhitelist = [];
    connectionTestResult.value = null;

    if (newVal) {
      const requestedDbId = newVal;
      fetchingSchemas.value = true;
      try {
        availableSchemas.value = await getSchemas(newVal);
        if (availableSchemas.value.length > 0) {
          selectedSchema.value = availableSchemas.value[0];
        }
      } catch {
        availableSchemas.value = [];
      } finally {
        fetchingSchemas.value = false;
      }

      try {
        const tools = await listAvailableMcpTools(requestedDbId);
        if (detail.value.dbManagementId === requestedDbId) {
          availableTools.value = tools;
        }
      } catch {
        if (detail.value.dbManagementId === requestedDbId) {
          availableTools.value = builtInTools.value;
          toast.error(
            "Custom tool catalog could not be loaded. Built-in tools remain available.",
          );
        }
      }
    } else {
      availableSchemas.value = [];
    }
  },
);

watch(
  () => selectedSchema.value,
  async (newVal) => {
    if (newVal && detail.value.dbManagementId) {
      fetchingTables.value = true;
      try {
        availableTables.value = await getTables(
          detail.value.dbManagementId,
          newVal,
        );
      } catch {
        availableTables.value = [];
      } finally {
        fetchingTables.value = false;
      }
    } else {
      availableTables.value = [];
    }
  },
);

watch(lifecycleDbManagementId, async (dbManagementId) => {
  const requestedSelection = [...lifecycleAllowedTools.value];
  lifecycleTools.value = builtInTools.value;

  if (!dbManagementId) {
    lifecycleAllowedTools.value = requestedSelection.filter((name) =>
      builtInToolNames.value.has(name),
    );
    return;
  }

  const requestedDbId = dbManagementId;
  try {
    const tools = await listAvailableMcpTools(requestedDbId);
    if (lifecycleDbManagementId.value !== requestedDbId) return;

    lifecycleTools.value = tools;
    const availableNames = new Set(tools.map((tool) => tool.name));
    lifecycleAllowedTools.value = requestedSelection.filter((name) =>
      availableNames.has(name),
    );
  } catch {
    if (lifecycleDbManagementId.value === requestedDbId) {
      lifecycleTools.value = builtInTools.value;
      lifecycleAllowedTools.value = requestedSelection.filter((name) =>
        builtInToolNames.value.has(name),
      );
      toast.error(
        "Tool catalog could not be loaded for this database. Only built-in tools are shown.",
      );
    }
  }
});

const tableOptions = computed(() =>
  availableTables.value.map((table) => ({
    label: table,
    value: `${selectedSchema.value}.${table}`,
  })),
);

const onboardingSnippets = computed(() =>
  createMcpOnboardingSnippets(mcpEndpoint.value, issuedPlaintextKey.value),
);

const load = async () => {
  loading.value = true;
  toolCatalogError.value = "";
  try {
    const [keysResult, dbManagementsResult, clientConfig, catalog] =
      await Promise.all([
        listMcpKeys(),
        listDbManagements(),
        getMcpClientConfig(),
        listAvailableMcpTools(),
      ]);

    const canonicalBuiltIns = catalog.filter((tool) => tool.isBuiltIn);
    if (canonicalBuiltIns.length === 0) {
      throw new Error("The server returned an empty built-in MCP tool catalog.");
    }

    keys.value = keysResult;
    dbManagements.value = dbManagementsResult;
    mcpEndpoint.value = clientConfig.mcpEndpoint;
    builtInTools.value = canonicalBuiltIns;
    availableTools.value = canonicalBuiltIns;
    lifecycleTools.value = canonicalBuiltIns;
    detail.value.allowedTools = resolveDefaultAllowedTools(canonicalBuiltIns);
    toolCatalogReady.value = true;

    const keyDbIds = [
      ...new Set(
        (keysResult as McpKeyItem[])
          .map((key) => key.dbManagementId)
          .filter(
            (dbManagementId): dbManagementId is number =>
              typeof dbManagementId === "number" && dbManagementId > 0,
          ),
      ),
    ];
    const catalogResults = await Promise.allSettled(
      keyDbIds.map(async (dbManagementId) => ({
        dbManagementId,
        tools: await listAvailableMcpTools(dbManagementId),
      })),
    );
    const catalogs: Record<number, AvailableMcpTool[]> = {};
    for (const result of catalogResults) {
      if (result.status === "fulfilled") {
        catalogs[result.value.dbManagementId] = result.value.tools;
      }
    }
    keyToolCatalogs.value = catalogs;
  } catch (error: any) {
    toolCatalogReady.value = false;
    toolCatalogError.value =
      error?.response?.data?.error ||
      error?.response?.data ||
      error?.message ||
      "Unable to load the MCP tool catalog.";
    toast.error(toolCatalogError.value);
  } finally {
    loading.value = false;
  }
};

const resetForm = () => {
  resetVeeForm();
  detail.value = createInitialMcpKeyDetail(
    resolveDefaultAllowedTools(builtInTools.value),
  );
  availableTools.value = builtInTools.value;
  customExpiresAt.value = "";
  isWhitelistEnabled.value = false;
  selectedSchema.value = undefined;
  issuedPlaintextKey.value = "";
  issuedKeyName.value = "";
};

const issue = async () => {
  try {
    if (!toolCatalogReady.value) {
      throw new Error("The MCP tool catalog must load before a key can be issued.");
    }
    if (detail.value.allowedTools.length === 0) {
      throw new Error("Select at least one tool. Empty selections cannot issue unrestricted MCP keys.");
    }

    const expiresAt = resolveMcpKeyExpiry(
      detail.value.expiresAt,
      customExpiresAt.value,
    );
    const tableWhitelist = serializeTableWhitelist(
      isWhitelistEnabled.value,
      detail.value.tableWhitelist,
    );
    issuing.value = true;
    const result = await issueMcpKey({
      name: values.name.trim(),
      expiresAt,
      allowedTools: detail.value.allowedTools.join(","),
      corsAllowedOrigins: detail.value.corsAllowedOrigins?.trim() || null,
      dbManagementId: detail.value.dbManagementId || 0,
      tableWhitelist,
      rateLimitMode: detail.value.rateLimitMode,
      permitLimitOverride:
        detail.value.rateLimitMode === "Custom"
          ? detail.value.permitLimitOverride
          : null,
      windowSecondsOverride:
        detail.value.rateLimitMode === "Custom"
          ? detail.value.windowSecondsOverride
          : null,
    });

    const issuedName = result.name || values.name;
    resetForm();
    await load();
    issuedPlaintextKey.value = result.plaintextKey || "";
    issuedKeyName.value = issuedName;
  } catch (error: any) {
    toast.error(
      error?.response?.data?.error ||
        error?.response?.data ||
        error?.message ||
        "Failed to issue MCP key.",
    );
  } finally {
    issuing.value = false;
  }
};
const onIssue = handleSubmit(issue);

const test = async () => {
  try {
    testing.value = true;
    connectionTestResult.value = null;
    const result = await testDbConnection({
      dbSettingMode: 0,
      dbManagementId: detail.value.dbManagementId ?? undefined,
    });
    connectionTestResult.value = {
      success: result.success,
      errorMessage: result.errorMessage || "Connection failed.",
    };
  } catch (error: any) {
    connectionTestResult.value = {
      success: false,
      errorMessage: error?.response?.data || "Connection failed.",
    };
  } finally {
    testing.value = false;
  }
};

const revoke = async (id: number) => {
  try {
    await revokeMcpKey(id);
    await load();
  } catch (error: any) {
    toast.error(error?.response?.data || "Failed to revoke key.");
  }
};

const toLocalDateTime = (value?: string | null) => {
  if (!value) return "";
  const date = new Date(value);
  const local = new Date(date.getTime() - date.getTimezoneOffset() * 60_000);
  return local.toISOString().slice(0, 16);
};

const lifecycleExpiry = () =>
  lifecycleExpiresAt.value
    ? new Date(lifecycleExpiresAt.value).toISOString()
    : null;

const parseCsvValues = (value?: string | null) =>
  value
    ? value
        .split(",")
        .map((item) => item.trim())
        .filter(Boolean)
    : [];

const parseAllowedTools = (value?: string | null) => parseCsvValues(value);

const resolveStoredKeyAccessPosture = (key: McpKeyItem) => {
  const allowedTools = parseAllowedTools(key.allowedTools);
  const tableWhitelist = parseCsvValues(key.tableWhitelist);
  const catalog =
    (key.dbManagementId ? keyToolCatalogs.value[key.dbManagementId] : undefined) ??
    builtInTools.value;
  const publishedNames = new Set(
    catalog.map((tool) => tool.name.toLocaleLowerCase()),
  );
  const unclassifiedToolCount = allowedTools.filter(
    (name) => !publishedNames.has(name.toLocaleLowerCase()),
  ).length;
  const catalogDmlTools = catalog
    .filter((tool) => tool.type === "DML")
    .map((tool) => tool.name);
  const catalogDdlTools = catalog
    .filter((tool) => tool.type === "DDL")
    .map((tool) => tool.name);

  return resolveMcpAccessPosture(
    allowedTools,
    catalogDmlTools,
    tableWhitelist.length > 0,
    tableWhitelist.length,
    unclassifiedToolCount,
    !key.allowedTools?.trim(),
    catalogDdlTools,
  );
};

const issuedKeyRows = computed(() =>
  visibleKeys.value.map((key) => ({
    key,
    posture: resolveStoredKeyAccessPosture(key),
  })),
);

const openLifecycle = (
  mode: "edit" | "rotate" | "clone",
  key: McpKeyItem,
) => {
  lifecycleMode.value = mode;
  lifecycleKey.value = key;
  lifecycleName.value = mode === "clone" ? `${key.name} Copy` : key.name;
  const reusableExpiry =
    key.expiresAt && new Date(key.expiresAt) > new Date()
      ? key.expiresAt
      : new Date(Date.now() + 30 * 24 * 60 * 60 * 1000).toISOString();
  lifecycleExpiresAt.value = toLocalDateTime(
    mode === "edit" ? key.expiresAt : reusableExpiry,
  );
  lifecycleAllowedTools.value = parseAllowedTools(key.allowedTools);
  lifecycleCors.value = key.corsAllowedOrigins || "";
  lifecycleDbManagementId.value = key.dbManagementId ?? null;
  lifecycleTableWhitelist.value = key.tableWhitelist || "";
  lifecycleRateLimitMode.value = key.rateLimitMode || "Inherit";
  lifecyclePermitLimit.value =
    key.permitLimitOverride || key.effectivePermitLimit || 120;
  lifecycleWindowSeconds.value =
    key.windowSecondsOverride || key.effectiveWindowSeconds || 60;
  gracePeriodMinutes.value = 0;
};

const saveLifecycle = async () => {
  if (!lifecycleKey.value || !lifecycleMode.value) return;
  if (lifecycleMode.value === "edit" && lifecycleAllowedTools.value.length === 0) {
    toast.error("Select at least one tool. Blank edits cannot grant unrestricted access.");
    return;
  }
  lifecycleSaving.value = true;
  try {
    let result;
    if (lifecycleMode.value === "edit") {
      result = await updateMcpKey(lifecycleKey.value.id, {
        name: lifecycleName.value.trim(),
        expiresAt: lifecycleExpiry(),
        allowedTools: lifecycleAllowedTools.value.join(","),
        corsAllowedOrigins: lifecycleCors.value.trim() || null,
        dbManagementId: lifecycleDbManagementId.value,
        tableWhitelist: lifecycleTableWhitelist.value.trim() || null,
        rateLimitMode: lifecycleRateLimitMode.value,
        permitLimitOverride:
          lifecycleRateLimitMode.value === "Custom"
            ? lifecyclePermitLimit.value
            : null,
        windowSecondsOverride:
          lifecycleRateLimitMode.value === "Custom"
            ? lifecycleWindowSeconds.value
            : null,
      });
      toast.success("MCP key settings updated.");
    } else if (lifecycleMode.value === "rotate") {
      result = await rotateMcpKey(lifecycleKey.value.id, {
        gracePeriodMinutes: gracePeriodMinutes.value,
        expiresAt: lifecycleExpiry(),
      });
      issuedPlaintextKey.value = result.plaintextKey || "";
      issuedKeyName.value = result.name || lifecycleKey.value.name;
      toast.success("MCP key rotated. Save the replacement key now.");
    } else {
      result = await cloneMcpKey(lifecycleKey.value.id, {
        name: lifecycleName.value.trim(),
        expiresAt: lifecycleExpiry(),
      });
      issuedPlaintextKey.value = result.plaintextKey || "";
      issuedKeyName.value = result.name || lifecycleName.value;
      toast.success("MCP key duplicated. Save the new key now.");
    }
    lifecycleMode.value = null;
    await load();
  } catch (error: any) {
    toast.error(
      error?.response?.data?.error ||
        error?.response?.data ||
        "MCP key lifecycle operation failed.",
    );
  } finally {
    lifecycleSaving.value = false;
  }
};

const copyIssuedKey = async () => {
  if (!issuedPlaintextKey.value) return;
  await navigator.clipboard.writeText(issuedPlaintextKey.value);
  toast.success("Key copied to clipboard.");
};

const copySnippet = async (value: string) => {
  await navigator.clipboard.writeText(value);
  toast.success("Configuration copied to clipboard.");
};

const closeOnboarding = () => {
  issuedPlaintextKey.value = "";
  issuedKeyName.value = "";
};

onMounted(async () => {
  await load();
  if (!canIssueKey.value || !toolCatalogReady.value) return;
  const context = route.query.databaseId;
  const databaseId = resolveInitialDatabaseSelection(context, dbManagements.value.map(db => db.id));
  databaseContextUnavailable.value = context !== undefined && databaseId === null;
  if (databaseId !== null && detail.value.dbManagementId === null) {
    detail.value.dbManagementId = databaseId;
    setFieldValue("dbManagementId", databaseId);
  }
});
</script>

<template>
  <div class="space-y-4">
    <Card v-if="route.query.databaseId !== undefined">
      <CardHeader>
        <CardTitle>{{ contextDatabase?.name || (contextId === null ? "Invalid database context" : `Database #${contextId}`) }}</CardTitle>
        <CardDescription>Issued keys filtered by database binding. The filter does not grant permissions or restrict the issuance form.</CardDescription>
      </CardHeader>
      <CardContent class="flex flex-wrap gap-2">
        <Button v-if="contextDatabase && canViewDatabases" variant="outline" as-child>
          <NuxtLink :to="`/runtime/db-management/${contextDatabase.id}`">Back to database</NuxtLink>
        </Button>
        <Button variant="outline" as-child><NuxtLink to="/runtime/mcp-keys">Show all keys</NuxtLink></Button>
      </CardContent>
    </Card>
    <div
      v-if="expiringSoonKeys.length"
      class="rounded-lg border border-amber-300 bg-amber-50 p-4 text-sm text-amber-900"
    >
      <div class="font-medium">
        {{ expiringSoonKeys.length }} active key(s) expire within 7 days
      </div>
      <div>{{ expiringSoonKeys.map((key) => key.name).join(", ") }}</div>
    </div>

    <Card v-if="canIssueKey">
      <CardHeader class="border-b">
        <CardTitle>Issue MCP Access Key</CardTitle>
        <CardDescription>
          Select a database, test its connection, and issue a scoped key. New keys are shown only once. Save the value immediately.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <div v-if="!loading && toolCatalogReady && !dbManagements.length" class="mt-4 rounded-lg border p-4 text-sm text-muted-foreground">
          Register a database before issuing a key.
          <Button v-if="canViewDatabases" size="sm" variant="outline" class="ml-2" as-child>
            <NuxtLink to="/runtime/db-management">View databases</NuxtLink>
          </Button>
        </div>
        <p v-if="databaseContextUnavailable && !detail.dbManagementId" role="alert" class="mt-4 text-sm text-destructive">
          The requested database is not available. Select the intended database explicitly.
        </p>
        <form class="space-y-6 pt-4" @submit.prevent="onIssue">
          <FieldGroup class="grid gap-4 md:grid-cols-2">
            <FormField name="name" rules="required" label="Name">
              <template #default="{ field }">
                <Input v-bind="field" id="name" placeholder="Claude Desktop Production" />
              </template>
            </FormField>

            <Field>
              <FieldLabel for="expiresMode">Expires</FieldLabel>
              <Select v-model="detail.expiresAt">
                <SelectTrigger id="expiresMode" class="w-full">
                  <SelectValue placeholder="Select expiry" />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem :value="null">Never</SelectItem>
                  <SelectItem :value="1">1 day</SelectItem>
                  <SelectItem :value="7">7 days</SelectItem>
                  <SelectItem :value="30">30 days</SelectItem>
                  <SelectItem :value="'custom'">Custom date/time</SelectItem>
                </SelectContent>
              </Select>
            </Field>
            <span class="md:col-span-2"><hr /></span>
            <Field v-if="detail.expiresAt === 'custom'" class="md:col-span-2">
              <FieldLabel for="customExpiresAt">Custom Expires At</FieldLabel>
              <Input id="customExpiresAt" v-model="customExpiresAt" type="datetime-local" />
            </Field>
            <Field>
              <FieldLabel for="rateLimitMode">Per-key rate limit</FieldLabel>
              <Select v-model="detail.rateLimitMode">
                <SelectTrigger id="rateLimitMode" class="w-full"><SelectValue /></SelectTrigger>
                <SelectContent>
                  <SelectItem value="Inherit">Use Security default</SelectItem>
                  <SelectItem value="Custom">Custom quota</SelectItem>
                  <SelectItem value="Unlimited">Unlimited</SelectItem>
                </SelectContent>
              </Select>
            </Field>
            <div v-if="detail.rateLimitMode === 'Custom'" class="grid grid-cols-2 gap-3">
              <Field>
                <FieldLabel for="permitLimitOverride">Requests</FieldLabel>
                <Input id="permitLimitOverride" v-model.number="detail.permitLimitOverride" type="number" min="1" max="1000000" />
              </Field>
              <Field>
                <FieldLabel for="windowSecondsOverride">Window (seconds)</FieldLabel>
                <Input id="windowSecondsOverride" v-model.number="detail.windowSecondsOverride" type="number" min="1" max="86400" />
              </Field>
            </div>
            <div
              v-else-if="detail.rateLimitMode === 'Unlimited'"
              class="rounded-md border border-amber-300 bg-amber-50 p-3 text-sm text-amber-900"
            >
              Disables only this key's request quota. IP throttling, SQL concurrency,
              row limits, timeouts, and applicable approval safeguards still apply.
            </div>
            <VeeField name="dbManagementId" rules="required" v-slot="{ errorMessage, meta: fieldMeta }">
              <Field>
                <FieldLabel>Database<RequiredStar /></FieldLabel>
                <div class="relative">
                  <Select :modelValue="detail.dbManagementId" @update:modelValue="(v: unknown) => { detail.dbManagementId = v as number | null; setFieldValue('dbManagementId', v as number | null) }">
                    <SelectTrigger class="w-full"><SelectValue placeholder="Select database connection" /></SelectTrigger>
                    <SelectContent>
                      <SelectItem v-for="db in dbManagements" :key="db.id" :value="db.id">
                        {{ db.name }} ({{ db.sqlProvider }})
                      </SelectItem>
                    </SelectContent>
                  </Select>
                  <TooltipProvider v-if="errorMessage && fieldMeta.touched">
                    <Tooltip>
                      <TooltipTrigger as-child>
                        <div class="absolute right-0 top-1/2 -translate-y-1/2 pr-3">
                          <CircleAlert class="size-4 text-destructive" />
                        </div>
                      </TooltipTrigger>
                      <TooltipContent side="top" align="end">{{ errorMessage }}</TooltipContent>
                    </Tooltip>
                  </TooltipProvider>
                  <div v-else-if="fieldMeta.touched && fieldMeta.valid" class="absolute right-0 top-1/2 -translate-y-1/2 pr-3">
                    <CircleCheck class="size-4 text-green-500" />
                  </div>
                </div>
              </Field>
            </VeeField>
            <span class="md:col-span-2"><hr /></span>
            <Field class="md:col-span-2">
              <div class="flex items-center justify-start gap-2">
                <FieldLabel>Restrict Data Access (Advanced)</FieldLabel>
                <TooltipProvider>
                  <Tooltip>
                    <TooltipTrigger as-child><CircleQuestionMark class="h-5 w-5 text-muted-foreground" /></TooltipTrigger>
                    <TooltipContent>
                      <p class="mt-1 text-xs text-background">
                        If enabled, you can restrict the tables that the AI can access.
                      </p>
                    </TooltipContent>
                  </Tooltip>
                </TooltipProvider>
                <Switch id="enable-whitelist" v-model="isWhitelistEnabled" />
              </div>
              <div v-if="!detail.dbManagementId && isWhitelistEnabled" class="py-12 border-2 border-dashed rounded-lg text-center text-muted-foreground">
                Please select a database connection first.
              </div>
              <div v-else-if="fetchingSchemas && isWhitelistEnabled" class="py-12 border-2 border-dashed rounded-lg text-center text-muted-foreground">
                Fetching schemas...
              </div>
              <Tabs v-else-if="isWhitelistEnabled" v-model="selectedSchema" class="w-full">
                <div class="flex items-center gap-4 mb-4">
                  <div class="flex-1 overflow-x-auto pb-2">
                    <TabsList class="inline-flex h-9 items-center justify-start rounded-lg bg-muted p-1 text-muted-foreground w-auto min-w-full">
                      <TabsTrigger
                        v-for="schema in availableSchemas"
                        :key="schema"
                        :value="schema"
                        class="inline-flex items-center justify-center whitespace-nowrap rounded-md px-3 py-1 text-sm font-medium ring-offset-background transition-all focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 disabled:pointer-events-none disabled:opacity-50 data-[state=active]:bg-background data-[state=active]:text-foreground data-[state=active]:shadow"
                      >
                        {{ schema }}
                      </TabsTrigger>
                    </TabsList>
                  </div>
                </div>
                <div v-if="!selectedSchema" class="py-20 border rounded-lg bg-muted/20 text-center text-muted-foreground">
                  Select a schema above to manage table whitelist.
                </div>
                <div v-else class="space-y-4">
                  <div v-if="fetchingTables" class="py-20 border rounded-lg bg-muted/20 text-center text-muted-foreground">
                    Fetching tables for {{ selectedSchema }}...
                  </div>
                  <Transfer
                    v-else
                    v-model="detail.tableWhitelist"
                    :options="tableOptions"
                    :disabled="fetchingTables"
                    :left-title="`Tables in ${selectedSchema}`"
                    right-title="Whitelist"
                  />
                  <p class="text-xs text-muted-foreground">
                    Selected tables: {{ detail.tableWhitelist.length || "None — select at least one table" }}
                  </p>
                </div>
              </Tabs>
            </Field>
            <span class="md:col-span-2"><hr /></span>
            <Field class="md:col-span-2">
              <div class="flex items-center justify-between gap-3">
                <FieldLabel>Allowed Tools (multi-select)</FieldLabel>
                <span v-if="toolCatalogReady" class="text-xs text-muted-foreground">
                  Server-managed catalog
                </span>
              </div>
              <div
                v-if="!toolCatalogReady"
                class="rounded-md border border-destructive/40 bg-destructive/5 p-3 text-sm text-destructive"
              >
                {{ toolCatalogError || "Loading MCP tool catalog..." }}
              </div>
              <MultiSelect
                v-else
                v-model="detail.allowedTools"
                :options="toolOptions"
                :placeholder="selectedToolLabel"
              >
                <template #option="{ option }">
                  <div class="flex items-center justify-between w-full">
                    <span class="truncate pr-2">{{ option.label }}</span>
                    <span
                      class="text-xs font-mono shrink-0"
                      :class="{
                        'text-red-500': option.risk === 'high' || option.risk === 'critical',
                        'text-yellow-500': option.risk === 'medium',
                        'text-emerald-500': option.risk === 'low',
                      }"
                    >
                      {{ option.value }}
                    </span>
                  </div>
                </template>
              </MultiSelect>
              <p v-if="toolCatalogReady" class="mt-2 text-xs text-muted-foreground">
                New keys start with four safe read/query tools. At least one tool must remain selected; DML is opt-in.
              </p>
              <div
                v-if="toolCatalogReady"
                class="mt-2 rounded-md border p-3 text-sm"
                :class="accessPostureClass(issueAccessPosture.level)"
              >
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <span class="text-xs font-semibold uppercase tracking-wide">Access posture</span>
                  <span class="font-medium">{{ issueAccessPosture.title }}</span>
                </div>
                <p class="mt-1 text-xs">{{ issueAccessPosture.description }}</p>
                <p class="mt-1 text-xs font-medium">Data scope: {{ issueAccessPosture.dataScope }}</p>
              </div>
              <div
                v-if="toolCatalogReady && issueRequiresElicitation"
                class="mt-2 rounded-md border border-amber-300 bg-amber-50 p-3 text-sm text-amber-900"
              >
                DML commits require configured approval. If MCP form Elicitation is selected, the client must support it; other approval providers use their own flow.
              </div>
              <div
                v-if="toolCatalogReady && issueHasDdl"
                class="mt-2 rounded-md border border-red-300 bg-red-50 p-3 text-sm text-red-900 dark:border-red-900 dark:bg-red-950/30 dark:text-red-200"
              >
                DDL access is high risk. A selected tool does not enable schema changes: the Host must explicitly enable DDL and require separate DDL approval plus live schema checks. Table whitelists are not DDL schema restrictions.
              </div>
            </Field>
            <Field class="md:col-span-2">
              <div class="flex items-center justify-start gap-2">
                <FieldLabel for="corsAllowedOrigins">CORS Allowed Origins</FieldLabel>
                <TooltipProvider>
                  <Tooltip>
                    <TooltipTrigger as-child><CircleQuestionMark class="h-5 w-5 text-muted-foreground" /></TooltipTrigger>
                    <TooltipContent>
                      <p class="mt-1 text-xs text-background">
                        Comma-separated origins. Leave empty to block browser cross-origin requests for this key.
                      </p>
                    </TooltipContent>
                  </Tooltip>
                </TooltipProvider>
              </div>
              <Input
                id="corsAllowedOrigins"
                v-model="detail.corsAllowedOrigins"
                placeholder="https://app.example.com, https://admin.example.com"
              />
            </Field>
          </FieldGroup>
          <span class="item-center flex justify-end gap-2">
            <TooltipProvider>
              <Tooltip :disabled="!connectionTestResult || connectionTestResult.success === true">
                <TooltipTrigger as-child>
                  <Button
                    type="button"
                    variant="outline"
                    :disabled="testing"
                    class="w-full md:w-auto flex items-center gap-2"
                    @click.prevent="test"
                  >
                    <Badge
                      :class="[
                        'h-5 min-w-5 rounded-full px-1 font-mono tabular-nums transition-colors',
                        !connectionTestResult
                          ? 'bg-slate-100 text-slate-500'
                          : connectionTestResult.success === true
                            ? 'bg-green-100 text-green-700 border-green-200'
                            : connectionTestResult.success === false
                              ? 'bg-red-100 text-red-700 border-red-200'
                              : 'bg-slate-100 text-slate-500',
                      ]"
                    >
                      <template v-if="connectionTestResult && connectionTestResult.success === true">✓</template>
                      <template v-else-if="connectionTestResult && connectionTestResult.success === false">✗</template>
                      <template v-else>?</template>
                    </Badge>
                    <span>{{ testing ? "Connecting..." : "Test DB Connection" }}</span>
                  </Button>
                </TooltipTrigger>
                <TooltipContent class="max-w-[300px] bg-red-950 text-white border-none">
                  <p class="font-mono text-xs">{{ connectionTestResult?.errorMessage }}</p>
                </TooltipContent>
              </Tooltip>
            </TooltipProvider>
            <Button
              type="submit"
              :disabled="
                !meta.valid ||
                !toolCatalogReady ||
                issuing ||
                (detail.expiresAt === 'custom' && !customExpiresAt) ||
                (isWhitelistEnabled && detail.tableWhitelist.length === 0) ||
                (detail.rateLimitMode === 'Custom' &&
                  (detail.permitLimitOverride < 1 || detail.windowSecondsOverride < 1))
              "
              class="w-full md:w-auto"
              v-permission="'create'"
            >
              <KeyRound />
              {{ issuing ? "Issuing..." : "Issue Key" }}
            </Button>
          </span>
        </form>
      </CardContent>
    </Card>

    <Card>
      <CardHeader class="border-b">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <CardTitle>Issued Keys</CardTitle>
          <Button variant="outline" size="sm" as-child><NuxtLink to="/runtime/mcp-playground">Open MCP Playground</NuxtLink></Button>
        </div>
        <CardDescription>
          Review effective access posture before rotating, duplicating, or broadening a key.
        </CardDescription>
      </CardHeader>
      <CardContent>
        <div v-if="loading" class="py-8 text-sm text-muted-foreground">Loading keys...</div>
        <div v-else-if="visibleKeys.length === 0" class="py-8 text-sm text-muted-foreground">{{ route.query.databaseId === undefined ? "No issued keys yet." : "No issued keys bound to this database." }}</div>
        <div v-else class="space-y-3 pt-4">
          <div
            v-for="{ key, posture } in issuedKeyRows"
            :key="key.id"
            class="rounded-lg border bg-card p-4 shadow-sm"
          >
            <div class="flex flex-col gap-3 md:flex-row md:items-start md:justify-between">
              <div class="min-w-0 space-y-2">
                <div class="flex flex-wrap items-center gap-2">
                  <span class="font-medium">{{ key.name }}</span>
                  <Badge variant="outline">
                    {{ key.isExpired ? "Expired" : key.isActive ? "Active" : "Revoked" }}
                  </Badge>
                  <Badge variant="outline" :class="accessPostureClass(posture.level)">
                    {{ posture.title }}
                  </Badge>
                  <Badge v-if="key.isExpiringSoon" variant="outline" class="border-amber-300 text-amber-700">
                    Expires within 7 days
                  </Badge>
                </div>
                <div class="text-xs text-muted-foreground">
                  Prefix <span class="font-mono">{{ key.keyPrefix }}</span>
                  <template v-if="key.dbManagementName || key.dbManagementId">
                    · {{ key.dbManagementName || `Missing connection #${key.dbManagementId}` }}
                  </template>
                  <template v-if="key.sqlProvider"> · {{ key.sqlProvider }}</template>
                </div>
              </div>
              <div class="flex flex-wrap gap-2">
                <Button v-if="!key.isBootstrapManaged" variant="outline" @click="openLifecycle('edit', key)" v-permission="'edit'">Edit</Button>
                <Button variant="outline" @click="openLifecycle('clone', key)" v-permission="'create'">Duplicate</Button>
                <Button v-if="!key.isBootstrapManaged" variant="outline" :disabled="!key.isActive" @click="openLifecycle('rotate', key)" v-permission="'edit'">Rotate</Button>
                <Button v-if="!key.isBootstrapManaged" variant="destructive" :disabled="!key.isActive" @click="revoke(key.id)" v-permission="'revoke'">Revoke</Button>
              </div>
            </div>

            <div class="mt-4 grid gap-3 sm:grid-cols-2 xl:grid-cols-4">
              <div class="rounded-md border bg-muted/20 p-3">
                <div class="text-xs font-medium uppercase tracking-wide text-muted-foreground">Access</div>
                <div class="mt-1 text-sm font-medium">{{ posture.title }}</div>
                <div class="mt-1 text-xs text-muted-foreground">{{ posture.description }}</div>
              </div>
              <div class="rounded-md border bg-muted/20 p-3">
                <div class="text-xs font-medium uppercase tracking-wide text-muted-foreground">Data scope</div>
                <div class="mt-1 text-sm font-medium">{{ posture.dataScope }}</div>
                <div class="mt-1 text-xs text-muted-foreground">
                  {{ key.tableWhitelist || "No table allowlist" }}
                </div>
              </div>
              <div class="rounded-md border bg-muted/20 p-3">
                <div class="text-xs font-medium uppercase tracking-wide text-muted-foreground">Usage</div>
                <div class="mt-1 text-sm font-medium">{{ key.lastUsedAt ? "Used" : "Never used" }}</div>
                <div class="mt-1 text-xs text-muted-foreground">Last used: {{ key.lastUsedAt || "never" }}</div>
              </div>
              <div class="rounded-md border bg-muted/20 p-3">
                <div class="text-xs font-medium uppercase tracking-wide text-muted-foreground">Rate limit</div>
                <div class="mt-1 text-sm font-medium">
                  <template v-if="key.rateLimitMode === 'Unlimited'">Unlimited</template>
                  <template v-else>{{ key.effectivePermitLimit }} / {{ key.effectiveWindowSeconds }}s</template>
                </div>
                <div class="mt-1 text-xs text-muted-foreground">
                  {{ key.rateLimitMode === "Custom" ? "Key override" : key.rateLimitMode === "Unlimited" ? "Per-key quota disabled" : "Security default" }}
                </div>
              </div>
            </div>

            <div class="mt-3 flex flex-wrap gap-x-5 gap-y-1 text-xs text-muted-foreground">
              <span>Tools: {{ key.allowedTools || "Legacy unrestricted (all current tools)" }}</span>
              <span>Expires: {{ key.expiresAt || "never" }}</span>
              <span>CORS: {{ key.corsAllowedOrigins || "none" }}</span>
            </div>
            <div
              v-if="posture.level === 'review'"
              class="mt-3 rounded-md border border-sky-300 bg-sky-50 p-3 text-xs text-sky-900 dark:border-sky-900 dark:bg-sky-950/30 dark:text-sky-200"
            >
              This key references a tool that is not in the database's current published catalog. Review the key before changing its access scope.
            </div>
          </div>
        </div>
      </CardContent>
    </Card>

    <Dialog :open="lifecycleMode !== null" @update:open="(open) => { if (!open) lifecycleMode = null }">
      <DialogContent>
        <DialogHeader>
          <DialogTitle>
            {{ lifecycleMode === "edit" ? "Edit MCP Key" : lifecycleMode === "rotate" ? "Rotate MCP Key" : "Duplicate MCP Key" }}
          </DialogTitle>
          <DialogDescription v-if="lifecycleMode === 'rotate'">
            A new secret is shown once. The old key is revoked immediately unless a grace period is set.
          </DialogDescription>
          <DialogDescription v-else-if="lifecycleMode === 'clone'">
            Copies database, tool, CORS, and table restrictions into a new key.
          </DialogDescription>
          <DialogDescription v-else>
            Changes take effect immediately and invalidate cached authorization.
          </DialogDescription>
        </DialogHeader>

        <div class="grid gap-4">
          <Field v-if="lifecycleMode !== 'rotate'">
            <FieldLabel>Name</FieldLabel>
            <Input v-model="lifecycleName" />
          </Field>
          <Field>
            <FieldLabel>Expires at</FieldLabel>
            <Input v-model="lifecycleExpiresAt" type="datetime-local" />
          </Field>
          <Field v-if="lifecycleMode === 'rotate'">
            <FieldLabel>Old key grace period (minutes)</FieldLabel>
            <Input v-model.number="gracePeriodMinutes" type="number" min="0" max="1440" />
          </Field>
          <template v-if="lifecycleMode === 'edit'">
            <Field>
              <FieldLabel>Database</FieldLabel>
              <Select v-model="lifecycleDbManagementId">
                <SelectTrigger class="w-full"><SelectValue placeholder="Select database connection" /></SelectTrigger>
                <SelectContent>
                  <SelectItem v-for="db in dbManagements" :key="db.id" :value="db.id">
                    {{ db.name }} ({{ db.sqlProvider }})
                  </SelectItem>
                </SelectContent>
              </Select>
            </Field>
            <Field>
              <FieldLabel>Allowed tools</FieldLabel>
              <MultiSelect
                v-model="lifecycleAllowedTools"
                :options="lifecycleToolOptions"
                :placeholder="lifecycleSelectedToolLabel"
              >
                <template #option="{ option }">
                  <div class="flex items-center justify-between w-full">
                    <span class="truncate pr-2">{{ option.label }}</span>
                    <span
                      class="text-xs font-mono shrink-0"
                      :class="{
                        'text-red-500': option.risk === 'high' || option.risk === 'critical',
                        'text-yellow-500': option.risk === 'medium',
                        'text-emerald-500': option.risk === 'low',
                      }"
                    >
                      {{ option.value }}
                    </span>
                  </div>
                </template>
              </MultiSelect>
              <div
                class="mt-2 rounded-md border p-3 text-xs"
                :class="accessPostureClass(lifecycleAccessPosture.level)"
              >
                <div class="flex flex-wrap items-center justify-between gap-2">
                  <span class="font-semibold uppercase tracking-wide">Access posture</span>
                  <span class="font-medium">{{ lifecycleAccessPosture.title }}</span>
                </div>
                <p class="mt-1">{{ lifecycleAccessPosture.description }}</p>
                <p class="mt-1 font-medium">Data scope: {{ lifecycleAccessPosture.dataScope }}</p>
              </div>
              <div
                v-if="lifecycleRequiresElicitation"
                class="mt-2 rounded-md border border-amber-300 bg-amber-50 p-3 text-xs text-amber-900"
              >
                DML commits require configured approval. MCP form Elicitation needs client support only when that provider is selected. To edit a legacy unrestricted key, select explicit tools first.
              </div>
              <div
                v-if="lifecycleHasDdl"
                class="mt-2 rounded-md border border-red-300 bg-red-50 p-3 text-xs text-red-900 dark:border-red-900 dark:bg-red-950/30 dark:text-red-200"
              >
                DDL requires an explicit execute_ddl_sql grant, separate DDL approval, an enabled Host, and live schema checks. Table whitelists do not scope DDL changes.
              </div>
            </Field>
            <Field>
              <FieldLabel>Table whitelist</FieldLabel>
              <Input v-model="lifecycleTableWhitelist" placeholder="schema.table, schema.table" />
            </Field>
            <Field>
              <FieldLabel>CORS allowed origins</FieldLabel>
              <Input v-model="lifecycleCors" placeholder="https://app.example.com" />
            </Field>
            <Field>
              <FieldLabel>Per-key rate limit</FieldLabel>
              <Select v-model="lifecycleRateLimitMode">
                <SelectTrigger class="w-full"><SelectValue /></SelectTrigger>
                <SelectContent>
                  <SelectItem value="Inherit">Use Security default</SelectItem>
                  <SelectItem value="Custom">Custom quota</SelectItem>
                  <SelectItem value="Unlimited">Unlimited</SelectItem>
                </SelectContent>
              </Select>
            </Field>
            <div v-if="lifecycleRateLimitMode === 'Custom'" class="grid grid-cols-2 gap-3">
              <Field>
                <FieldLabel>Requests</FieldLabel>
                <Input v-model.number="lifecyclePermitLimit" type="number" min="1" max="1000000" />
              </Field>
              <Field>
                <FieldLabel>Window (seconds)</FieldLabel>
                <Input v-model.number="lifecycleWindowSeconds" type="number" min="1" max="86400" />
              </Field>
            </div>
            <div
              v-else-if="lifecycleRateLimitMode === 'Unlimited'"
              class="rounded-md border border-amber-300 bg-amber-50 p-3 text-sm text-amber-900"
            >
              Only the per-key request quota is disabled; other safety controls remain active.
            </div>
          </template>
        </div>

        <DialogFooter>
          <Button variant="outline" @click="lifecycleMode = null">Cancel</Button>
          <Button
            :disabled="
              lifecycleSaving ||
              (lifecycleMode !== 'rotate' && !lifecycleName.trim()) ||
              (lifecycleMode === 'rotate' && (gracePeriodMinutes < 0 || gracePeriodMinutes > 1440)) ||
              (lifecycleMode === 'edit' && lifecycleRateLimitMode === 'Custom' &&
                (lifecyclePermitLimit < 1 || lifecycleWindowSeconds < 1))
            "
            @click="saveLifecycle"
          >
            {{ lifecycleSaving ? "Saving..." : lifecycleMode === "edit" ? "Save changes" : lifecycleMode === "rotate" ? "Rotate key" : "Duplicate key" }}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <Dialog :open="Boolean(issuedPlaintextKey)" @update:open="(open) => { if (!open) closeOnboarding() }">
      <DialogContent class="max-h-[90vh] overflow-y-auto sm:max-w-3xl">
        <DialogHeader>
          <DialogTitle>Save and connect {{ issuedKeyName || "this MCP key" }}</DialogTitle>
          <DialogDescription>
            This secret and every generated configuration are available only in this dialog. Closing it permanently removes the plaintext value from the Admin UI.
          </DialogDescription>
        </DialogHeader>

        <div class="space-y-4">
          <div class="rounded border border-amber-300 bg-amber-50 p-3 text-sm text-amber-900">
            Treat copied snippets as secrets. Do not commit them to source control or paste them into tickets.
          </div>
          <Field>
            <FieldLabel>One-time key value</FieldLabel>
            <div class="break-all rounded border bg-muted/40 p-3 font-mono text-xs">{{ issuedPlaintextKey }}</div>
            <Button class="mt-2" size="sm" variant="outline" @click="copyIssuedKey">Copy key</Button>
          </Field>
          <Field>
            <FieldLabel>MCP endpoint</FieldLabel>
            <Input :model-value="mcpEndpoint" readonly />
            <p class="text-xs text-muted-foreground">Configured by the server through Mcp:PublicEndpoint.</p>
          </Field>

          <Tabs default-value="claude">
            <TabsList>
              <TabsTrigger value="claude">Claude Desktop</TabsTrigger>
              <TabsTrigger value="cursor">Cursor</TabsTrigger>
              <TabsTrigger value="vscode">Visual Studio Code</TabsTrigger>
              <TabsTrigger value="generic">Generic HTTP</TabsTrigger>
            </TabsList>
            <TabsContent value="claude" class="space-y-2">
              <p class="text-xs text-muted-foreground">
                Add this direct HTTP entry to Claude Desktop's MCP configuration. It connects without a local Node.js bridge.
              </p>
              <Textarea :model-value="onboardingSnippets.claudeDesktop" readonly class="min-h-48 font-mono text-xs" />
              <Button size="sm" variant="outline" @click="copySnippet(onboardingSnippets.claudeDesktop)">Copy Claude config</Button>
            </TabsContent>
            <TabsContent value="cursor" class="space-y-2">
              <p class="text-xs text-muted-foreground">Add this entry to Cursor's MCP configuration.</p>
              <Textarea :model-value="onboardingSnippets.cursor" readonly class="min-h-48 font-mono text-xs" />
              <Button size="sm" variant="outline" @click="copySnippet(onboardingSnippets.cursor)">Copy Cursor config</Button>
            </TabsContent>
            <TabsContent value="vscode" class="space-y-2">
              <p class="text-xs text-muted-foreground">Add this entry to Visual Studio Code's MCP configuration.</p>
              <Textarea :model-value="onboardingSnippets.vscode" readonly class="min-h-48 font-mono text-xs" />
              <Button size="sm" variant="outline" @click="copySnippet(onboardingSnippets.vscode)">Copy VS Code config</Button>
            </TabsContent>
            <TabsContent value="generic" class="space-y-2">
              <p class="text-xs text-muted-foreground">Generic Streamable HTTP client connection object.</p>
              <Textarea :model-value="onboardingSnippets.genericHttp" readonly class="min-h-40 font-mono text-xs" />
              <Button size="sm" variant="outline" @click="copySnippet(onboardingSnippets.genericHttp)">Copy HTTP config</Button>
            </TabsContent>
          </Tabs>
        </div>

        <DialogFooter>
          <Button variant="destructive" @click="closeOnboarding">I saved it — close and forget secret</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </div>
</template>