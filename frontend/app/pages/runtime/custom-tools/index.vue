<script setup lang="ts">
import { computed, onMounted, ref, watch } from "vue";
import { parseDmlPreview } from "@/lib/safeDmlPresentation";
import { Button } from "@/components/ui/button";
import {
  Card,
  CardContent,
  CardDescription,
  CardHeader,
  CardTitle,
} from "@/components/ui/card";
import {
  Dialog,
  DialogContent,
  DialogHeader,
  DialogTitle,
  DialogDescription,
  DialogFooter,
} from "@/components/ui/dialog";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { Field, FieldGroup, FieldLabel } from "@/components/ui/field";
import {
  Tooltip,
  TooltipContent,
  TooltipProvider,
  TooltipTrigger,
} from "@/components/ui/tooltip";
import { CircleAlert, CircleCheck, Plus, Trash2, Edit2, Save, X, Play, Upload, Ban, History, Download } from "@lucide/vue";
import {
  listCustomSqlTools,
  getCustomSqlTool,
  createCustomSqlTool,
  updateCustomSqlTool,
  deleteCustomSqlTool,
  testExecuteCustomSqlTool,
  publishCustomSqlTool,
  disableCustomSqlTool,
  listCustomSqlToolRevisions,
  rollbackCustomSqlTool,
  getCustomSqlToolImpact,
  exportCustomSqlTool,
  importCustomSqlTool,
  listCustomToolTemplates,
  type CustomToolTemplateDefinition,
  type CustomSqlTool,
  type CustomSqlToolRevision,
  type TestExecuteResult,
  type CustomSqlToolImpact,
} from "@/api/custom-tools";
import {
  listDbManagements,
  type DbManagement,
} from "@/api/db-management";

import { filterDatabaseRecords, parseDatabaseContextId } from "@/lib/databaseContext";
import DatabaseSchemaExplorer from "@/components/runtime/DatabaseSchemaExplorer.vue";
import { inspectTemplateParameters, buildTestArguments, draftMatchesSaved, parseQueryResult, type StudioParameter } from "@/lib/customToolStudio";
import { oneDark } from "@codemirror/theme-one-dark";
import FormField from "@/components/FormField.vue";
import { toast } from "vue-sonner"
import { useForm } from "vee-validate";

definePageMeta({
  layout: "default",
  permission: "/runtime/custom-tools.view",
});

interface ToolFormValues {
  name: string
  description: string
  type: 'Query' | 'DML'
  sqlTemplate: string
  dbManagementId: number | null
}

const { meta, values, setValues, setFieldValue, resetForm: resetVeeForm, handleSubmit } = useForm<ToolFormValues>({
  initialValues: {
    name: "",
    description: "",
    type: "Query",
    sqlTemplate: "",
    dbManagementId: null,
  },
})

const sqlTemplatePlaceholder = computed(() => values.type === "DML"
  ? "DELETE FROM order_details WHERE order_id = {{ orderId }};\n\nDELETE FROM orders WHERE id = {{ orderId }};"
  : "SELECT name FROM customers WHERE status = {{ status }}")

const tools = ref<CustomSqlTool[]>([]);
const loading = ref(false);
const saving = ref(false);
const editingId = ref<number | null>(null);
const colorMode = useColorMode();
const parameters = ref<StudioParameter[]>([]);
const savedDraft = ref<CustomSqlTool | null>(null);
const templateDiagnostics = computed(() => inspectTemplateParameters(values.sqlTemplate, parameters.value));
const matchesSaved = computed(() => savedDraft.value !== null && draftMatchesSaved(values, savedDraft.value, parameters.value));
const addMissingParameters = () => {
  parameters.value.push(...templateDiagnostics.value.missing.map(name => ({ name, type: "string", description: "" })));
};

const dbs = ref<DbManagement[]>([]);
const route = useRoute();
const { $can } = useNuxtApp();
const contextId = computed(() => parseDatabaseContextId(route.query.databaseId));
const contextDatabase = computed(() => dbs.value.find(db => db.id === contextId.value));
const visibleTools = computed(() => filterDatabaseRecords(tools.value, route.query.databaseId));

// Test Execute state
const isTestDialogOpen = ref(false);
const testDbId = ref<number | null>(null);
const testParamValues = ref<Record<string, string | null>>(Object.create(null));
const testingDraft = ref<CustomSqlTool | null>(null);
const openingTest = ref(false);
const testParameters = ref<StudioParameter[]>([]);
const queryPreview = computed(() => testingDraft.value?.type === "Query" && testResult.value?.success ? parseQueryResult(testResult.value.data) : null);
const publishReview = ref<CustomSqlToolImpact | null>(null);
const publishDraft = ref<CustomSqlTool | null>(null);
const publishing = ref(false);
const publishReviewOpen = ref(false);
const testExecuting = ref(false);
const testResult = ref<TestExecuteResult | null>(null);
const dmlPreview = computed(() => testingDraft.value?.type === "DML" && testResult.value?.success ? parseDmlPreview(testResult.value.data) : null);
watch(testParamValues, () => { testResult.value = null; }, { deep: true });
const isHistoryDialogOpen = ref(false);
const historyTool = ref<CustomSqlTool | null>(null);
const revisions = ref<CustomSqlToolRevision[]>([]);

const openTestDialog = async () => {
  if (testExecuting.value || openingTest.value) return;
  if (!editingId.value || !matchesSaved.value || !$can("/runtime/custom-tools.edit")) {
    toast.error("Save the current draft before testing it.");
    return;
  }
  openingTest.value = true;
  try {
    const current = await getCustomSqlTool(editingId.value);
    if (!draftMatchesSaved(values, current, parameters.value)) {
      toast.error("The saved draft changed. Reload it before testing.");
      return;
    }
    testingDraft.value = current;
    testDbId.value = current.dbManagementId ?? null;
    testParameters.value = JSON.parse(current.parametersJson || "[]");
    testParamValues.value = Object.create(null);
    testResult.value = null;
    isTestDialogOpen.value = true;
  } catch (error: any) {
    toast.error(getErrorMessage(error, "Failed to load the saved draft."));
  } finally {
    openingTest.value = false;
  }
};

const runTestExecute = async () => {
  const draft = testingDraft.value;
  if (!draft || testExecuting.value || !$can("/runtime/custom-tools.edit")) return;
  testExecuting.value = true;
  testResult.value = null;
  try {
    const args = buildTestArguments(testParameters.value, testParamValues.value);
    const current = await getCustomSqlTool(draft.id);
    if (!draftMatchesSaved(draft, current, testParameters.value)) {
      throw new Error("The saved draft changed. Close the test and reload the draft.");
    }
    testResult.value = await testExecuteCustomSqlTool({ toolId: draft.id, parameters: args });
  } catch (error: any) {
    testResult.value = { success: false, error: getErrorMessage(error, error instanceof Error ? error.message : "Failed to execute test.") };
  } finally {
    testExecuting.value = false;
  }
};

const getErrorMessage = (error: any, fallback: string) => {
  const data = error?.response?.data;
  if (!data) return fallback;
  if (typeof data === "string") return data;
  if (Array.isArray(data.errors)) {
    return [data.error, ...data.errors].filter(Boolean).join("\n");
  }
  if (data.error) return [data.error, data.detail].filter(Boolean).join("\n");
  if (data.title) return data.title;
  return fallback;
};

const loadDbs = async () => {
  try {
    dbs.value = await listDbManagements();
  } catch (e: any) {
    toast.error(getErrorMessage(e, "Failed to load databases."));
  }
};

const load = async () => {
  loading.value = true;
  try {
    tools.value = await listCustomSqlTools();
  } finally {
    loading.value = false;
  }
};

const resetForm = () => {
  resetVeeForm()
  setFieldValue("dbManagementId", contextDatabase.value?.id ?? null);
  parameters.value = []
  editingId.value = null;
  savedDraft.value = null;
};

const addParameter = () => {
  parameters.value.push({ name: "", type: "string", description: "" });
};

const removeParameter = (index: number) => {
  parameters.value.splice(index, 1);
};

const startEdit = (tool: CustomSqlTool) => {
  savedDraft.value = tool;
  editingId.value = tool.id;
  setValues({
    name: tool.name,
    description: tool.description,
    type: tool.type,
    sqlTemplate: tool.sqlTemplate,
    dbManagementId: tool.dbManagementId ?? null,
  })
  parameters.value = tool.parametersJson ? JSON.parse(tool.parametersJson) : [];
  window.scrollTo({ top: 0, behavior: "smooth" });
};

const save = async () => {
  if (!values.dbManagementId) {
    toast.error("Please bind the tool to a database.");
    return;
  }
  if (templateDiagnostics.value.invalid.length || templateDiagnostics.value.duplicates.length) {
    toast.error("Fix invalid or duplicate parameter declarations.");
    return;
  }

  saving.value = true;
  try {
    const v = values
    const payload = {
      name: v.name,
      description: v.description,
      type: v.type,
      sqlTemplate: v.sqlTemplate,
      dbManagementId: v.dbManagementId,
      parametersJson: JSON.stringify(parameters.value),
    };

    const saved = editingId.value
      ? await updateCustomSqlTool(editingId.value, { ...payload, id: editingId.value })
      : await createCustomSqlTool(payload);
    startEdit(saved);
    toast.success($can("/runtime/custom-tools.edit") ? "Draft saved. You can now test the saved definition." : "Draft saved.");
    await load();
  } catch (error: any) {
    toast.error(getErrorMessage(error, "Failed to save tool."));
  } finally {
    saving.value = false;
  }
};
const onSave = handleSubmit(save)

const remove = async (id: number) => {
  if (!confirm("Are you sure you want to delete this tool?")) return;

  try {
    await deleteCustomSqlTool(id);
    await load();
  } catch (error: any) {
    toast.error(getErrorMessage(error, "Failed to delete tool."));
  }
};
const dbName = (id?: number | null) => dbs.value.find((db) => db.id === id)?.name ?? "Unbound";

const publish = async (tool: CustomSqlTool) => {
  if (publishing.value) return;
  if (editingId.value === tool.id && !matchesSaved.value) {
    toast.error("Save the current edits before reviewing publication.");
    return;
  }
  publishing.value = true;
  try {
    const current = await getCustomSqlTool(tool.id);
    const impact = await getCustomSqlToolImpact(tool.id);
    publishDraft.value = current;
    publishReview.value = impact;
    publishReviewOpen.value = true;
  } catch (error: any) {
    toast.error(getErrorMessage(error, "Failed to review publication."));
  } finally {
    publishing.value = false;
  }
};

const confirmPublish = async () => {
  const draft = publishDraft.value;
  if (!draft || publishing.value || !$can("/runtime/custom-tools.edit")) return;
  publishing.value = true;
  try {
    const current = await getCustomSqlTool(draft.id);
    if (!draftMatchesSaved(draft, current, JSON.parse(draft.parametersJson || "[]"))) {
      throw new Error("The saved draft changed. Review publication again.");
    }
    const latestImpact = await getCustomSqlToolImpact(draft.id);
    if (JSON.stringify(latestImpact) !== JSON.stringify(publishReview.value)) {
      publishReview.value = latestImpact;
      toast.error("Publication impact changed. Review the updated details before confirming.");
      return;
    }
    const published = await publishCustomSqlTool(draft.id);
    if (editingId.value === draft.id && matchesSaved.value) startEdit(published);
    publishReviewOpen.value = false;
    toast.success(`${draft.name} published.`);
    await load();
  } catch (error: any) {
    toast.error(getErrorMessage(error, error instanceof Error ? error.message : "Failed to publish tool."));
  } finally {
    publishing.value = false;
  }
};

const disable = async (tool: CustomSqlTool) => {
  try {
    await disableCustomSqlTool(tool.id);
    toast.success(`${tool.name} disabled for new MCP sessions.`);
    await load();
  } catch (error: any) {
    toast.error(getErrorMessage(error, "Failed to disable tool."));
  }
};

const importOpen = ref(false);
const importing = ref(false);
const importText = ref("");
const importDbId = ref<number | null>(null);
let importReadGeneration = 0;
const templates = ref<CustomToolTemplateDefinition[]>([]);
const loadingTemplates = ref(false);
const templateLoadFailed = ref(false);
const selectedTemplateName = ref("");
const selectedTemplate = computed(() => templates.value.find(
  template => template.definition.name === selectedTemplateName.value,
));
const loadTemplates = async () => {
  if (loadingTemplates.value || templates.value.length) return;
  loadingTemplates.value = true;
  templateLoadFailed.value = false;
  try {
    templates.value = await listCustomToolTemplates();
  } catch {
    templateLoadFailed.value = true;
  } finally {
    loadingTemplates.value = false;
  }
};
const useTemplate = () => {
  const template = selectedTemplate.value;
  if (!template || importing.value) return;
  if (importText.value.trim() && !confirm("Replace the current import text with this template?")) return;
  importReadGeneration++;
  importText.value = JSON.stringify(template.definition, null, 2);
};
const importDefinition = computed<Record<string, unknown> | null>(() => {
  if (!importText.value || new TextEncoder().encode(importText.value).length > 2 * 1024 * 1024 - 128) return null;
  try {
    const value: unknown = JSON.parse(importText.value);
    return value && typeof value === "object" && !Array.isArray(value)
      ? value as Record<string, unknown> : null;
  } catch {
    return null;
  }
});
const openImport = () => {
  importReadGeneration++;
  importText.value = "";
  importDbId.value = null;
  selectedTemplateName.value = "";
  importOpen.value = true;
  void loadTemplates();
};
const chooseImportFile = async (event: Event) => {
  const input = event.target as HTMLInputElement;
  const file = input.files?.[0];
  if (!file) return;
  input.value = "";
  const generation = ++importReadGeneration;
  importText.value = "";
  if (file.size > 2 * 1024 * 1024 - 128) {
    toast.error("The portable definition exceeds the import size limit.");
    return;
  }
  try {
    const text = await file.text();
    if (generation === importReadGeneration && importOpen.value && !importing.value) importText.value = text;
  } catch {
    toast.error("Could not read the selected file.");
  }
};
const confirmImport = async () => {
  const definition = importDefinition.value;
  const dbId = importDbId.value;
  if (!definition || !dbId || importing.value || !$can("/runtime/custom-tools.create")) return;
  importing.value = true;
  importReadGeneration++;
  try {
    const draft = await importCustomSqlTool(dbId, definition);
    importOpen.value = false;
    importText.value = "";
    toast.success(`Imported ${draft.name} as a new draft. Review and publish separately.`);
    await load();
  } catch (error: any) {
    toast.error(getErrorMessage(error, "Import failed. No publication was requested."));
  } finally {
    importing.value = false;
  }
};
const downloadDefinition = async (tool: CustomSqlTool, revisionId?: number) => {
  try {
    const definition = await exportCustomSqlTool(tool.id, revisionId);
    const file = new Blob([JSON.stringify(definition, null, 2) + "\n"], { type: "application/json" });
    const url = URL.createObjectURL(file);
    const link = document.createElement("a");
    link.href = url;
    const name = definition.name.replace(/[^A-Za-z0-9_-]/g, "_");
    link.download = `${name}${revisionId === undefined ? "-draft" : "-revision-" + revisionId}.json`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  } catch (error: any) {
    toast.error(getErrorMessage(error, "Failed to export the saved definition."));
  }
};

const openHistory = async (tool: CustomSqlTool) => {
  historyTool.value = tool;
  revisions.value = await listCustomSqlToolRevisions(tool.id);
  isHistoryDialogOpen.value = true;
};

const rollback = async (revision: CustomSqlToolRevision) => {
  if (!historyTool.value || !confirm(`Publish a new revision from revision ${revision.revisionNumber}?`)) return;
  try {
    await rollbackCustomSqlTool(historyTool.value.id, revision.id);
    toast.success(`Rolled back by publishing revision ${revision.revisionNumber} as a new revision.`);
    revisions.value = await listCustomSqlToolRevisions(historyTool.value.id);
    await load();
  } catch (error: any) {
    toast.error(getErrorMessage(error, "Failed to roll back tool."));
  }
};

onMounted(async () => {
  await load();
  await loadDbs();
  if (!editingId.value && values.dbManagementId === null && contextDatabase.value && $can("/runtime/custom-tools.create")) {
    setFieldValue("dbManagementId", contextDatabase.value.id);
  }
});
</script>

<template>
  <div class="space-y-6">
    <Card v-if="route.query.databaseId !== undefined">
      <CardHeader>
        <CardTitle>{{ contextDatabase?.name || (contextId === null ? "Invalid database context" : `Database #${contextId}`) }}</CardTitle>
        <CardDescription>Tools filtered by current draft database binding, not published revision exposure. The filter does not grant permissions or restrict the editor.</CardDescription>
      </CardHeader>
      <CardContent class="flex flex-wrap gap-2">
        <Button v-if="contextDatabase && $can('/runtime/db-management.view')" variant="outline" as-child>
          <NuxtLink :to="`/runtime/db-management/${contextDatabase.id}`">Back to database</NuxtLink>
        </Button>
        <Button variant="outline" as-child><NuxtLink to="/runtime/custom-tools">Show all tools</NuxtLink></Button>
      </CardContent>
    </Card>
    <!-- Tool Editor -->
    <Card v-if="editingId ? $can('/runtime/custom-tools.edit') : $can('/runtime/custom-tools.create')">
      <CardHeader class="border-b">
        <CardTitle>{{
          editingId ? "Edit Custom Tool Draft" : "Create Custom Tool Draft"
        }}</CardTitle>
        <CardDescription>
          Define, save, test and review a SQL-backed MCP tool before publishing.
        </CardDescription>
      </CardHeader>
      <CardContent class="pt-6">
        <div v-if="values.dbManagementId && $can('/runtime/db-management.view')" class="mb-4">
          <DatabaseSchemaExplorer :key="values.dbManagementId" :database-id="values.dbManagementId" />
        </div>
        <form class="space-y-6" @submit.prevent="onSave">
          <FieldGroup class="grid gap-4 md:grid-cols-2">
            <FormField name="name" rules="required" label="Tool Name" helpText="Snake case recommended. This is how the LLM will see it.">
              <template #default="{ field }">
                <Input v-bind="field" id="name" placeholder="e.g., get_vip_customers" />
              </template>
            </FormField>

            <Field>
              <FieldLabel for="type">Operation Type</FieldLabel>
              <Select :modelValue="values.type" @update:modelValue="(v: unknown) => setFieldValue('type', (v ?? 'Query') as 'Query' | 'DML')">
                <SelectTrigger id="type">
                  <SelectValue placeholder="Select type" />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="Query">Query (SELECT)</SelectItem>
                  <SelectItem value="DML">DML (INSERT/UPDATE/DELETE)</SelectItem>
                </SelectContent>
              </Select>
              <div
                v-if="values.type === 'DML'"
                class="mt-2 rounded-md border border-amber-300 bg-amber-50 p-3 text-sm text-amber-900"
              >
                Published DML requires MCP form Elicitation for every commit. Separate multiple DML statements with semicolons; they are approved once and execute as one atomic transaction. Any revalidation or execution failure rolls back the entire transaction.
              </div>
            </Field>

            <Field class="md:col-span-2">
              <FieldLabel for="database">Bound Database</FieldLabel>
              <Select :modelValue="values.dbManagementId" @update:modelValue="(v: unknown) => setFieldValue('dbManagementId', Number(v))">
                <SelectTrigger id="database">
                  <SelectValue placeholder="Select the only database where this tool is available" />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem v-for="db in dbs" :key="db.id" :value="db.id">{{ db.name }} ({{ db.sqlProvider }})</SelectItem>
                </SelectContent>
              </Select>
              <p class="text-[0.7rem] text-muted-foreground">Only MCP keys bound to this database can discover or execute the published tool.</p>
            </Field>

            <FormField name="description" rules="required" label="Description (for LLM)" class="md:col-span-2">
              <template #default="{ field }">
                <Textarea v-bind="field" id="description"
                  placeholder="Describe what this tool does and when to use it..." />
              </template>
            </FormField>

            <VeeField name="sqlTemplate" rules="required" v-slot="{ field, handleChange, errorMessage, meta: fieldMeta }">
              <Field class="md:col-span-2">
                <div class="flex items-center justify-between mb-2">
                  <FieldLabel for="sql-template" class="mb-0">SQL Template</FieldLabel>
                  <div class="flex items-center gap-2">
                    <Button variant="default" size="sm"
                      class="h-7 text-xs bg-emerald-600 hover:bg-emerald-700 text-white"
                      @click="openTestDialog" type="button"
                      :disabled="!matchesSaved || saving || openingTest || testExecuting || !$can('/runtime/custom-tools.edit')">
                      <Play class="size-3 mr-1" /> Test saved draft
                    </Button>
                  </div>
                </div>

                <div class="space-y-2">
                  <div
                    class="border rounded-md overflow-hidden focus-within:ring-1 focus-within:ring-primary focus-within:border-primary transition-shadow">
                    <NuxtCodeMirror :key="colorMode.value" id="sql-template" :editable="true"
                      :theme="colorMode.value === 'dark' ? oneDark : undefined" :basic-setup="true"
                      :indent-with-tab="true" :modelValue="field.value" @update:modelValue="(v: string) => handleChange(v ?? '')"
                      :style="{
                        minHeight: '150px',
                        maxHeight: '400px',
                        overflowY: 'auto',
                      }" :placeholder="sqlTemplatePlaceholder" />
                  </div>
                  <div class="flex justify-between items-start">
                    <div class="space-y-1 text-[0.7rem] text-muted-foreground">
                      <p>
                        SQL is parsed into the same AST as the built-in SQL tools at publish and execution time.
                      </p>
                      <p v-if="values.type === 'DML'">
                        Multiple statements are previewed together. Production execution uses one approval and one database transaction, so all statements commit or all statements roll back.
                      </p>
                      <p v-pre>
                        Use unquoted {{ parameterName }} placeholders for values. Identifiers and SQL fragments cannot be parameters.
                      </p>
                    </div>
                    <TooltipProvider v-if="errorMessage && fieldMeta.touched">
                      <Tooltip>
                        <TooltipTrigger as-child>
                          <span class="cursor-default">
                            <CircleAlert class="size-4 text-destructive" />
                          </span>
                        </TooltipTrigger>
                        <TooltipContent side="top" align="end">
                          {{ errorMessage }}
                        </TooltipContent>
                      </Tooltip>
                    </TooltipProvider>
                    <CircleCheck
                      v-else-if="fieldMeta.touched && fieldMeta.valid"
                      class="size-4 text-green-500"
                    />
                  </div>
                </div>
              </Field>
            </VeeField>
          </FieldGroup>

          <p class="text-xs text-muted-foreground">{{ matchesSaved ? "Current editor matches the saved draft." : "Save changes before testing. Tests execute the persisted definition, not unsaved SQL." }}</p>
          <!-- Parameters Section -->
          <div class="space-y-4">
            <div class="flex items-center justify-between">
              <h3 class="text-sm font-medium">
                Parameter contract
              </h3>
              <Button type="button" variant="outline" size="sm" @click="addParameter">
                <Plus class="size-4 mr-1" /> Add Parameter
              </Button>
            </div>

            <div class="rounded-lg border p-3 text-sm space-y-2">
              <p class="text-xs text-muted-foreground">Textual placeholder suggestions only; the server validates SQL tokens, dialect and parameter values.</p>
              <p v-if="templateDiagnostics.missing.length">Missing declarations: {{ templateDiagnostics.missing.join(", ") }}</p>
              <Button v-if="templateDiagnostics.missing.length" type="button" size="sm" variant="outline" @click="addMissingParameters">Add missing parameters as string</Button>
              <p v-if="templateDiagnostics.unused.length">Unused declarations: {{ templateDiagnostics.unused.join(", ") }}</p>
              <p v-if="templateDiagnostics.invalid.length" class="text-destructive">Invalid declarations: {{ templateDiagnostics.invalid.join(", ") }}</p>
              <p v-if="templateDiagnostics.duplicates.length" class="text-destructive">Duplicate declarations: {{ templateDiagnostics.duplicates.join(", ") }}</p>
            </div>
            <div v-if="parameters.length === 0"
              class="text-xs text-muted-foreground border rounded-lg p-4 bg-muted/20 text-center">
              No parameters defined yet.
            </div>

            <div v-for="(p, index) in parameters" :key="index"
              class="flex items-start gap-3 p-3 border rounded-lg bg-muted/5 group">

              <div class="grid grid-cols-12 gap-3 flex-1">
                <Field class="col-span-3">
                  <FieldLabel class="text-[0.65rem] uppercase tracking-wider text-muted-foreground">Name</FieldLabel>
                  <Input v-model="p.name" placeholder="eg. id" />
                </Field>

                <Field class="col-span-3">
                  <FieldLabel class="text-[0.65rem] uppercase tracking-wider text-muted-foreground">Type</FieldLabel>
                  <Select v-model="p.type">
                    <SelectTrigger>
                      <SelectValue />
                    </SelectTrigger>
                    <SelectContent>
                      <SelectItem value="string">string</SelectItem>
                      <SelectItem value="number">number</SelectItem>
                      <SelectItem value="boolean">boolean</SelectItem>
                    </SelectContent>
                  </Select>
                </Field>

                <Field class="col-span-6">
                  <FieldLabel class="text-[0.65rem] uppercase tracking-wider text-muted-foreground">Description</FieldLabel>
                  <Input v-model="p.description" placeholder="eg. User unique ID" />
                </Field>
              </div>

              <Button type="button" variant="outline" size="icon" @click="removeParameter(index)"
                class="mt-7 text-destructive">
                <X class="size-4" />
              </Button>
            </div>
          </div>

          <div class="flex justify-end gap-2 pt-4">
            <Button v-if="editingId" type="button" variant="ghost" @click="resetForm">
              Cancel
            </Button>
            <Button v-if="savedDraft && matchesSaved && $can('/runtime/custom-tools.edit')" type="button" variant="outline" :disabled="publishing || saving" @click="publish(savedDraft)">Review publication</Button>
            <Button type="submit" :disabled="!meta.valid || saving || !values.dbManagementId || !!templateDiagnostics.invalid.length || !!templateDiagnostics.duplicates.length" v-permission="[editingId ? 'edit' : 'create']">
              <Save v-if="!saving" class="size-4 mr-2" />
              {{
                saving ? "Saving..." : "Save Draft"
              }}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>

    <!-- Tools List -->
    <Card>
      <CardHeader class="border-b">
        <div class="flex flex-wrap items-center justify-between gap-2">
          <CardTitle>Registered Custom Tools</CardTitle>
          <Button v-if="$can('/runtime/custom-tools.create')" variant="outline" @click="openImport">Import or use template</Button>
        </div>
      </CardHeader>
      <CardContent class="pt-6">
        <div v-if="loading" class="py-8 text-sm text-muted-foreground text-center">
          Loading tools...
        </div>
        <div v-else-if="visibleTools.length === 0" class="py-8 text-sm text-muted-foreground text-center">
          {{ route.query.databaseId === undefined ? "No custom tools defined yet." : "No tools with this draft database binding." }}
        </div>
        <div v-else class="grid gap-4 lg:grid-cols-2">
          <div v-for="tool in visibleTools" :key="tool.id"
            class="flex flex-col rounded-lg border bg-card p-4 shadow-sm group hover:border-primary/50 transition-colors">
            <div class="flex items-start justify-between mb-2">
              <div>
                <div class="flex items-center gap-2">
                  <span class="font-bold text-sm">{{ tool.name }}</span>
                  <span class="px-1.5 py-0.5 rounded text-[0.6rem] font-bold uppercase tracking-wider" :class="tool.type === 'DML'
                      ? 'bg-red-100 text-red-700'
                      : 'bg-blue-100 text-blue-700'
                    ">
                    {{ tool.type }}
                  </span>
                  <span class="px-1.5 py-0.5 rounded text-[0.6rem] font-bold uppercase tracking-wider"
                    :class="tool.status === 'Published' ? 'bg-emerald-100 text-emerald-700' : tool.status === 'Disabled' ? 'bg-zinc-200 text-zinc-700' : 'bg-amber-100 text-amber-700'">
                    {{ tool.status }}
                  </span>
                </div>
                <p class="text-xs text-muted-foreground line-clamp-2 mt-1">
                  {{ tool.description }}
                </p>
              </div>
              <div class="flex flex-wrap gap-1">
                <Button variant="ghost" size="icon" class="h-8 w-8" title="Export saved draft" aria-label="Export saved draft" @click="downloadDefinition(tool)">
                  <Download class="size-4" />
                </Button>
                <Button variant="ghost" size="icon" class="h-8 w-8" title="Revision history" @click="openHistory(tool)">
                  <History class="size-4" />
                </Button>
                <Button variant="ghost" size="icon" class="h-8 w-8 text-emerald-700" title="Publish current draft" @click="publish(tool)" v-permission="'edit'">
                  <Upload class="size-4" />
                </Button>
                <Button v-if="tool.status === 'Published'" variant="ghost" size="icon" class="h-8 w-8" title="Disable for new sessions" @click="disable(tool)" v-permission="'edit'">
                  <Ban class="size-4" />
                </Button>
                <Button variant="ghost" size="icon" class="h-8 w-8" @click="startEdit(tool)" v-permission="'edit'">
                  <Edit2 class="size-4" />
                </Button>
                <Button variant="ghost" size="icon" class="h-8 w-8 text-destructive" @click="remove(tool.id)" v-permission="'delete'">
                  <Trash2 class="size-4" />
                </Button>
              </div>
            </div>

            <div class="mt-auto pt-3 border-t flex items-center justify-between gap-3 text-[0.65rem] text-muted-foreground">
              <span>DB: {{ dbName(tool.dbManagementId) }}</span>
              <span>{{
                tool.parametersJson
                  ? JSON.parse(tool.parametersJson).length
                  : 0
              }}
                parameters</span>
              <span>Updated:
                {{
                  new Date(
                    tool.lastModifiedAt || tool.createdAt,
                  ).toLocaleString()
                }}</span>
            </div>
          </div>
        </div>
      </CardContent>
    </Card>

    <!-- Test Execute Dialog -->
    <Dialog v-model:open="isTestDialogOpen">
      <DialogContent class="sm:max-w-2xl max-h-[85vh] flex flex-col">
        <DialogHeader>
          <DialogTitle>Test Execute Tool</DialogTitle>
          <DialogDescription>
            Run the saved draft using administrator access, not an MCP key. DML tests are preview-only and never commit. A successful test does not establish MCP key authorization.
          </DialogDescription>
        </DialogHeader>

        <div class="flex-1 overflow-y-auto space-y-4 py-4">
          <div class="rounded-md border p-3 text-sm">Target database: <strong>{{ dbName(testDbId) }}</strong></div>

          <div v-if="testParameters.length > 0" class="space-y-3">
            <h4 class="text-sm font-medium">Parameters</h4>
            <div v-for="p in testParameters" :key="p.name" class="rounded-md border p-3 space-y-2">
              <label :for="'test-param-' + p.name" class="text-sm font-medium">{{ p.name }} · {{ p.type }}</label>
              <p v-if="p.description" class="text-xs text-muted-foreground">{{ p.description }}</p>
              <div class="flex flex-wrap items-center gap-2">
                <select v-if="p.type === 'boolean'" :id="'test-param-' + p.name" :value="testParamValues[p.name] ?? ''" :disabled="testExecuting || testParamValues[p.name] === null" class="h-9 rounded-md border bg-background px-2" @change="testParamValues[p.name] = ($event.target as HTMLSelectElement).value">
                  <option value="">Choose a value</option><option value="true">true</option><option value="false">false</option>
                </select>
                <Input v-else :id="'test-param-' + p.name" class="flex-1" :model-value="testParamValues[p.name] ?? ''" :disabled="testExecuting || testParamValues[p.name] === null" :placeholder="p.type === 'number' ? 'Exact numeric text' : 'String value'" @update:model-value="(v: unknown) => { testParamValues[p.name] = String(v ?? '') }" />
                <Button v-if="p.type === 'string'" size="sm" variant="outline" :disabled="testExecuting" @click="testParamValues[p.name] = ''">Empty string</Button>
                <Button size="sm" variant="outline" :disabled="testExecuting" @click="testParamValues[p.name] = testParamValues[p.name] === null ? '' : null">{{ testParamValues[p.name] === null ? "Use value" : "Set NULL" }}</Button>
              </div>
              <p v-if="testParamValues[p.name] === null" class="text-xs text-muted-foreground">Explicit SQL NULL</p>
            </div>
          </div>

          <div v-if="testResult" class="space-y-2">
            <h4 class="text-sm font-medium" :class="testResult.success && (testingDraft?.type !== 'DML' || dmlPreview) ? 'text-green-600' : 'text-red-600'">
              {{ testResult.success ? testingDraft?.type === 'DML' ? (dmlPreview ? 'Preview succeeded — no commit' : 'Unrecognized preview response') : 'Query test succeeded' : 'Error' }}
            </h4>
            <div v-if="dmlPreview" class="space-y-3">
              <div class="rounded-md border border-amber-500/50 p-3 text-sm space-y-1">
                <p class="font-medium">{{ dmlPreview.statements.length }} statement(s) · {{ dmlPreview.totalAffectedRows }} preview affected rows</p>
                <p>Compile, validate and preview only. This is not an approval, a commit, or a guarantee that the later production row set will match. Production execution must revalidate and pass its configured approval policy.</p>
              </div>
              <div v-for="statement in dmlPreview.statements" :key="statement.index" class="rounded-md border p-3 space-y-2 text-sm">
                <p class="font-medium">Statement {{ statement.index }} · {{ statement.operation }} · {{ statement.table }}</p>
                <p>Preview affected rows: {{ statement.affectedRows }}</p>
                <p class="text-xs text-muted-foreground">Showing {{ Math.min(statement.preview.length, 20) }} of {{ statement.preview.length }} returned preview rows. These are not committed or RETURNING rows. Numeric display may be rounded; original JSON is below.</p>
                <pre class="max-h-48 overflow-auto whitespace-pre-wrap rounded bg-muted p-2 text-xs">{{ JSON.stringify(statement.preview.slice(0, 20), null, 2) }}</pre>
              </div>
            </div>
            <p v-else-if="testingDraft?.type === 'DML' && testResult.success" class="text-sm text-muted-foreground">No recognized non-committing preview was returned. Inspect the raw response; do not infer approval or commit.</p>
            <div v-if="queryPreview" class="space-y-2">
              <p class="text-xs text-muted-foreground">Showing {{ queryPreview.rows.length }} of {{ queryPreview.total }} returned rows. Numeric values in this table may be rounded by JavaScript; use raw JSON for the original response.</p>
              <div class="overflow-auto max-h-60 rounded-md border">
                <table class="w-full text-left text-xs"><thead><tr><th v-for="column in queryPreview.columns" :key="column" class="border-b p-2">{{ column }}</th></tr></thead>
                  <tbody><tr v-for="(row, index) in queryPreview.rows" :key="index"><td v-for="column in queryPreview.columns" :key="column" class="border-b p-2 whitespace-pre-wrap">{{ Object.hasOwn(row, column) ? JSON.stringify(row[column]) : "—" }}</td></tr></tbody>
                </table>
              </div>
            </div>
            <details v-if="queryPreview || dmlPreview"><summary class="cursor-pointer text-sm">Raw JSON</summary><pre class="border rounded-md p-3 text-xs overflow-auto max-h-60 whitespace-pre-wrap">{{ testResult.data }}</pre></details>
            <pre v-else class="border rounded-md p-3 text-xs bg-muted/20 overflow-auto max-h-60 whitespace-pre-wrap font-mono">{{ testResult.success ? testResult.data : testResult.error }}</pre>
          </div>
        </div>

        <DialogFooter class="border-t pt-4">
          <Button variant="outline" :disabled="testExecuting" @click="isTestDialogOpen = false">Close</Button>
          <Button @click="runTestExecute" :disabled="testExecuting || !testDbId">
            {{ testExecuting ? "Running..." : testingDraft?.type === "DML" ? "Preview DML" : "Execute query" }}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <Dialog v-model:open="publishReviewOpen">
      <DialogContent class="sm:max-w-2xl max-h-[85vh] flex flex-col">
        <DialogHeader><DialogTitle>Review publication · {{ publishDraft?.name }}</DialogTitle><DialogDescription>Publishing creates a new immutable revision. Review the saved draft and the current exposure impact before confirming.</DialogDescription></DialogHeader>
        <div v-if="publishReview && publishDraft" class="space-y-4 overflow-y-auto py-3 text-sm">
          <p>Draft target: <strong>{{ publishReview.draftDatabaseName || dbName(publishDraft.dbManagementId) }}</strong> · {{ publishDraft.type }}</p>
          <p>Published target: {{ publishReview.publishedDatabaseName || "None" }}</p>
          <p>SQL changed: {{ publishReview.sqlChanged ? "Yes" : "No" }}</p>
          <pre class="max-h-40 overflow-auto rounded-md border p-3 text-xs whitespace-pre-wrap">{{ publishDraft.sqlTemplate }}</pre>
          <div><h4 class="font-medium">Breaking changes</h4><p v-if="!publishReview.breakingChanges.length" class="text-muted-foreground">None reported.</p><ul v-else class="list-disc pl-5"><li v-for="change in publishReview.breakingChanges" :key="change">{{ change }}</li></ul></div>
          <div><h4 class="font-medium">Currently exposed keys ({{ publishReview.currentlyExposedToKeys.length }})</h4><p v-for="key in publishReview.currentlyExposedToKeys" :key="key.id">{{ key.name }} · {{ key.keyPrefix }}</p></div>
          <div><h4 class="font-medium">Would expose to keys ({{ publishReview.wouldExposeToKeys.length }})</h4><p v-for="key in publishReview.wouldExposeToKeys" :key="key.id">{{ key.name }} · {{ key.keyPrefix }}</p></div>
          <p v-if="publishDraft.type === 'DML'" class="rounded-md border border-amber-300 p-3">Production DML remains subject to approval, revalidation and transaction controls. Publication does not grant a new key permission.</p>
        </div>
        <DialogFooter><Button variant="outline" :disabled="publishing" @click="publishReviewOpen = false">Cancel</Button><Button :disabled="publishing || !publishReview" @click="confirmPublish">{{ publishing ? "Reviewing..." : "Publish revision" }}</Button></DialogFooter>
      </DialogContent>
    </Dialog>

    <Dialog v-model:open="importOpen">
      <DialogContent class="sm:max-w-2xl max-h-[85vh] overflow-y-auto">
        <DialogHeader>
          <DialogTitle>Import or use a template</DialogTitle>
          <DialogDescription>Choose a destination database. Import creates a new draft only; it never overwrites, publishes, executes SQL or changes key grants. SQL and descriptions may contain sensitive content.</DialogDescription>
        </DialogHeader>
        <FieldGroup>
          <Field>
            <FieldLabel for="tool-template">Starter template (optional)</FieldLabel>
            <p v-if="loadingTemplates" class="text-sm text-muted-foreground">Loading templates...</p>
            <div v-else-if="templateLoadFailed" class="flex flex-wrap items-center gap-2">
              <p class="text-sm text-muted-foreground">Templates unavailable. You can still import a definition.</p>
              <Button variant="outline" size="sm" :disabled="importing" @click="loadTemplates">Retry</Button>
            </div>
            <Select v-else :modelValue="selectedTemplateName" :disabled="importing" @update:modelValue="(v: unknown) => selectedTemplateName = String(v ?? '')">
              <SelectTrigger id="tool-template"><SelectValue placeholder="Choose a starter template" /></SelectTrigger>
              <SelectContent>
                <SelectItem v-for="template in templates" :key="template.definition.name" :value="template.definition.name">{{ template.title }} · {{ template.definition.type }}</SelectItem>
              </SelectContent>
            </Select>
            <div v-if="selectedTemplate" class="space-y-2 rounded-md border p-3 text-sm">
              <p>{{ selectedTemplate.definition.description }}</p>
              <p class="text-muted-foreground">Assumed schema: {{ selectedTemplate.requiredSchema }}</p>
              <pre class="max-h-32 overflow-auto whitespace-pre-wrap rounded bg-muted p-2 text-xs">{{ selectedTemplate.definition.sqlTemplate }}</pre>
              <p class="text-xs text-muted-foreground">Adapt the table and column names in the JSON below. These assumptions are not verified against your live database. Test the saved draft before publishing.</p>
              <Button variant="outline" size="sm" :disabled="importing" @click="useTemplate">Use this template</Button>
            </div>
          </Field>
          <Field>
            <FieldLabel for="import-file">JSON file</FieldLabel>
            <input id="import-file" type="file" accept=".json,application/json" class="w-full rounded-md border p-2 text-sm" :disabled="importing" @change="chooseImportFile" />
          </Field>
          <Field>
            <FieldLabel for="import-json">Definition JSON</FieldLabel>
            <Textarea id="import-json" v-model="importText" rows="8" :disabled="importing" />
            <p v-if="importText && !importDefinition" class="text-sm text-destructive">Enter a JSON object within the size limit.</p>
          </Field>
          <Field>
            <FieldLabel for="import-database">Destination database</FieldLabel>
            <Select :modelValue="importDbId" :disabled="importing" @update:modelValue="(v: unknown) => importDbId = Number(v)">
              <SelectTrigger id="import-database"><SelectValue placeholder="Select destination database" /></SelectTrigger>
              <SelectContent>
                <SelectItem v-for="db in dbs" :key="db.id" :value="db.id">{{ db.name }} ({{ db.sqlProvider }})</SelectItem>
              </SelectContent>
            </Select>
          </Field>
          <p v-if="importDefinition?.type === 'DML'" class="text-sm text-muted-foreground">DML remains subject to explicit publication, key authorization and runtime approval.</p>
        </FieldGroup>
        <DialogFooter>
          <Button variant="outline" :disabled="importing" @click="importOpen = false">Cancel</Button>
          <Button :disabled="!importDefinition || !importDbId || importing" @click="confirmImport">{{ importing ? "Importing..." : "Create imported draft" }}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>

    <Dialog v-model:open="isHistoryDialogOpen">
      <DialogContent class="sm:max-w-3xl max-h-[85vh] flex flex-col">
        <DialogHeader>
          <DialogTitle>Revision history · {{ historyTool?.name }}</DialogTitle>
          <DialogDescription>Published revisions are immutable. Rollback creates and publishes a new revision.</DialogDescription>
        </DialogHeader>
        <div class="flex-1 overflow-y-auto space-y-3 py-4">
          <div v-if="revisions.length === 0" class="text-sm text-muted-foreground">No published revisions yet.</div>
          <div v-for="revision in revisions" :key="revision.id" class="rounded-md border p-3 space-y-2">
            <div class="flex items-center justify-between gap-3">
              <div>
                <strong class="text-sm">Revision {{ revision.revisionNumber }}</strong>
                <p class="text-xs text-muted-foreground">{{ new Date(revision.publishedAt).toLocaleString() }} · {{ revision.publishedBy || 'unknown actor' }} · DB {{ dbName(revision.dbManagementId) }}</p>
              </div>
              <div class="flex flex-wrap gap-2">
                <Button v-if="historyTool" size="sm" variant="outline" @click="downloadDefinition(historyTool, revision.id)">Export revision</Button>
                <Button size="sm" variant="outline" @click="rollback(revision)" v-permission="'edit'">Rollback</Button>
              </div>
            </div>
            <pre class="text-xs bg-muted/30 rounded p-2 overflow-auto max-h-36 whitespace-pre-wrap">{{ revision.sqlTemplate }}</pre>
          </div>
        </div>
        <DialogFooter><Button variant="outline" @click="isHistoryDialogOpen = false">Close</Button></DialogFooter>
      </DialogContent>
    </Dialog>
  </div>
</template>