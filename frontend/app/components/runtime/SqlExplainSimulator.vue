<script setup lang="ts">
import { computed, onMounted, ref, watch } from "vue";
import { toast } from "vue-sonner";
import {
  explainSql,
  getSqlExplainContext,
  type SqlExplainContext,
  type SqlExplainResult,
  type SqlExplainRequest,
} from "@/api/security";
import SqlCompilerEvidence from "@/components/runtime/SqlCompilerEvidence.vue";
import ComboboxInput from "@/components/ComboboxInput.vue";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import {
  Card,
  CardContent,
  CardDescription,
  CardHeader,
  CardTitle,
} from "@/components/ui/card";
import {
  GLOBAL_POLICY_LABEL,
  accessKeyOptions,
  databaseLabel,
  databaseOptions,
  explainOutcome,
  formatParameterValue,
  resolveAccessKey,
  resolveDatabase,
  initialExplainDatabase,
  resolveExplainScope,
  diagnosticLocation,
  sameExplainRequest,
} from "@/lib/sqlExplainPresentation";

const props = defineProps<{ databaseContext?: unknown }>();
const dialects = ["Postgres", "MySQL", "MsSqlServer", "Oracle", "Sqlite", "Firebird"];
const context = ref<SqlExplainContext>({ databases: [], accessKeys: [] });
const loadingContext = ref(true);
const contextError = ref("");
const contextNotice = ref("");
const explainError = ref("");
const explaining = ref(false);
const selectedDatabaseLabel = ref("");
const selectedAccessKeyLabel = ref(GLOBAL_POLICY_LABEL);
const statementType = ref<"Query" | "DML">("Query");
const sourceDialect = ref("");
const sql = ref("SELECT 1");
const submitted = ref<SqlExplainRequest | null>(null);
const result = ref<SqlExplainResult | null>(null);

const dbOptions = computed(() => databaseOptions(context.value));
const selectedDatabase = computed(() =>
  resolveDatabase(context.value, selectedDatabaseLabel.value),
);
const keyOptions = computed(() =>
  accessKeyOptions(context.value, selectedDatabase.value?.id),
);
const selectedAccessKey = computed(() =>
  resolveAccessKey(context.value, selectedAccessKeyLabel.value),
);
const currentRequest = computed<SqlExplainRequest | null>(() => {
  const database = selectedDatabase.value;
  if (!database || !sql.value.trim()) return null;
  const scope = resolveExplainScope(context.value, database.id, selectedAccessKeyLabel.value);
  if (!scope.valid) return null;
  return { dbManagementId: database.id, sql: sql.value, statementType: statementType.value, sourceDialect: sourceDialect.value || database.sqlProvider, accessKeyId: scope.accessKeyId };
});
const outcome = computed(() => (result.value ? explainOutcome(result.value) : null));

watch(selectedDatabaseLabel, () => {
  sourceDialect.value = selectedDatabase.value?.sqlProvider ?? "";
  selectedAccessKeyLabel.value = GLOBAL_POLICY_LABEL;
  contextNotice.value = "";
}, { flush: "sync" });

watch(currentRequest, () => {
  result.value = null;
  submitted.value = null;
  explainError.value = "";
}, { flush: "sync" });

const loadContext = async () => {
  loadingContext.value = true;
  contextError.value = "";
  contextNotice.value = "";
  result.value = null;
  submitted.value = null;
  explainError.value = "";
  selectedDatabaseLabel.value = "";
  selectedAccessKeyLabel.value = GLOBAL_POLICY_LABEL;
  sourceDialect.value = "";
  try {
    context.value = await getSqlExplainContext();
    const initial = initialExplainDatabase(context.value, props.databaseContext);
    if (initial) selectedDatabaseLabel.value = databaseLabel(initial);
    else if (props.databaseContext !== undefined) contextNotice.value = "The requested database is unavailable. Select a target explicitly.";
    else if (!context.value.databases.length) contextNotice.value = "No registered databases are available.";
  } catch {
    context.value = { databases: [], accessKeys: [] };
    contextError.value = "Failed to load SQL explain context.";
  } finally {
    loadingContext.value = false;
  }
};

const runExplain = async () => {
  const request = currentRequest.value;
  if (!request || explaining.value || loadingContext.value) return;
  explaining.value = true;
  result.value = null;
  submitted.value = null;
  explainError.value = "";
  try {
    const response = await explainSql(request);
    if (currentRequest.value && sameExplainRequest(request, currentRequest.value)) {
      submitted.value = request;
      result.value = response;
    }
  } catch (error: any) {
    if (currentRequest.value && sameExplainRequest(request, currentRequest.value)) {
      explainError.value = error?.response?.data?.error || "SQL explain request failed.";
      toast.error(explainError.value);
    }
  } finally {
    explaining.value = false;
  }
};

onMounted(loadContext);
</script>

<template>
  <Card>
    <CardHeader class="border-b">
      <div class="flex flex-wrap items-start justify-between gap-3">
        <div>
          <CardTitle>SQL Inspector</CardTitle>
          <CardDescription>
            Run the real compiler against the current security policy, runtime database profile,
            and optional MCP key scope.
          </CardDescription>
        </div>
        <Badge variant="outline">Compile only · no SQL is executed</Badge>
      </div>
    </CardHeader>

    <CardContent class="space-y-5 pt-5">
      <div
        class="rounded-lg border border-sky-300 bg-sky-50 p-3 text-sm text-sky-900 dark:border-sky-900 dark:bg-sky-950/30 dark:text-sky-100"
      >
        The simulator may open the target database connection only to verify its runtime capability
        profile. It never executes the SQL text, starts a mutation transaction, or requests DML
        approval.
      </div>

      <div v-if="contextError" role="alert" class="rounded-md border p-3 text-sm text-destructive">
        {{ contextError }} <Button variant="outline" size="sm" :disabled="loadingContext || explaining" @click="loadContext">Retry</Button>
      </div>
      <p v-if="contextNotice" role="status" class="text-sm text-muted-foreground">{{ contextNotice }}</p>
      <div class="grid gap-4 md:grid-cols-2 xl:grid-cols-4">
        <label class="space-y-2 text-sm">
          <span class="font-medium">Target database</span>
          <ComboboxInput
            v-model="selectedDatabaseLabel"
            :options="dbOptions"
            :allow-custom="false"
            :disabled="loadingContext || explaining"
            placeholder="Select database..."
            search-placeholder="Search databases..."
            class="w-full"
          />
        </label>

        <label class="space-y-2 text-sm">
          <span class="font-medium">Statement type</span>
          <select
            v-model="statementType"
            :disabled="explaining"
            class="flex h-9 w-full rounded-md border border-input bg-background px-3 py-1 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50"
          >
            <option value="Query">Query</option>
            <option value="DML">DML</option>
          </select>
        </label>

        <label class="space-y-2 text-sm">
          <span class="font-medium">Source dialect</span>
          <ComboboxInput
            v-model="sourceDialect"
            :options="dialects"
            :disabled="explaining"
            :allow-custom="false"
            placeholder="Use target provider..."
            search-placeholder="Search dialects..."
            class="w-full"
          />
        </label>

        <label class="space-y-2 text-sm">
          <span class="font-medium">MCP key scope</span>
          <ComboboxInput
            v-model="selectedAccessKeyLabel"
            :options="keyOptions"
            :allow-custom="false"
            :disabled="!selectedDatabase || explaining"
            placeholder="Global policy only"
            search-placeholder="Search keys..."
            class="w-full"
          />
        </label>
      </div>

      <label class="block space-y-2 text-sm">
        <span class="font-medium">SQL</span>
        <textarea
          v-model="sql"
          :disabled="explaining"
          rows="7"
          spellcheck="false"
          class="min-h-36 w-full resize-y rounded-md border border-input bg-background px-3 py-2 font-mono text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50"
          placeholder="Enter SELECT or DML SQL..."
        />
      </label>

      <div class="flex flex-wrap items-center justify-between gap-3">
        <p class="text-xs text-muted-foreground">
          <template v-if="selectedAccessKey">
            Simulating key <span class="font-medium">{{ selectedAccessKey.name }}</span> against its
            current tool and table scope. This does not authenticate the key or verify live execution permissions.
          </template>
          <template v-else>
            Global policy mode does not apply an MCP key table whitelist. This simulation does not authenticate the key or verify live execution permissions.
          </template>
        </p>
        <Button :disabled="explaining || loadingContext || !currentRequest" @click="runExplain">
          {{ explaining ? "Explaining..." : "Explain SQL" }}
        </Button>
      </div>

      <p v-if="explainError" role="alert" class="text-sm text-destructive">{{ explainError }}</p>
      <div v-if="result && submitted" class="space-y-4 border-t pt-5">
        <div class="flex flex-wrap items-center gap-2">
          <Badge
            variant="outline"
            :class="
              outcome?.tone === 'success'
                ? 'border-emerald-300 bg-emerald-50 text-emerald-800 dark:border-emerald-900 dark:bg-emerald-950/30 dark:text-emerald-200'
                : 'border-red-300 bg-red-50 text-red-800 dark:border-red-900 dark:bg-red-950/30 dark:text-red-200'
            "
          >
            {{ outcome?.label }}
          </Badge>
          <span class="text-sm text-muted-foreground">{{ outcome?.detail }}</span>
          <Badge variant="outline">Executed: {{ result.executed ? "yes" : "no" }}</Badge>
        </div>

        <div class="rounded-md border p-3 text-sm space-y-2">
          <p class="font-medium">Submitted compilation · {{ result.statementType }} · {{ result.sourceDialect }} → {{ result.targetProvider }}</p>
          <p class="text-xs text-muted-foreground">Database #{{ submitted.dbManagementId }} · {{ submitted.accessKeyId == null ? "Global policy" : "Simulated key #" + submitted.accessKeyId }} · {{ result.statements.length }} rendered statement(s). Compile-only evidence is not an execution guarantee.</p>
          <details><summary class="cursor-pointer text-xs font-medium">Original SQL</summary><pre class="mt-2 max-h-48 overflow-auto whitespace-pre-wrap rounded bg-muted p-3 text-xs">{{ submitted.sql }}</pre></details>
        </div>
        <div class="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <div class="rounded-lg border p-3">
            <div class="text-xs text-muted-foreground">Tool scope</div>
            <div class="mt-1 text-sm font-medium">{{ result.scope.toolScope }}</div>
            <div class="mt-1 text-xs text-muted-foreground">
              {{ result.scope.requiredTool }} · {{ result.scope.toolAllowed ? "allowed" : "denied" }}
            </div>
          </div>
          <div class="rounded-lg border p-3">
            <div class="text-xs text-muted-foreground">Table scope</div>
            <div class="mt-1 text-sm font-medium">{{ result.scope.tableScope }}</div>
            <div v-if="result.scope.accessKeyName" class="mt-1 text-xs text-muted-foreground">
              {{ result.scope.accessKeyName }} · {{ result.scope.keyActive ? "Active" : "Inactive or expired" }}
            </div>
            <details v-if="result.scope.allowedTables.length" class="mt-2 text-xs"><summary class="cursor-pointer">Allowed tables</summary><p class="break-all">{{ result.scope.allowedTables.join(", ") }}</p></details>
          </div>
          <div class="rounded-lg border p-3">
            <div class="text-xs text-muted-foreground">Query row cap</div>
            <div class="mt-1 text-sm font-medium">{{ result.policy.queryMaxRows }}</div>
            <div class="mt-1 text-xs text-muted-foreground">
              Timeout {{ result.policy.queryTimeoutSeconds }}s
            </div>
          </div>
          <div class="rounded-lg border p-3">
            <div class="text-xs text-muted-foreground">DML affected-row cap</div>
            <div class="mt-1 text-sm font-medium">{{ result.policy.dmlMaxAffectedRows }}</div>
            <div class="mt-1 text-xs text-muted-foreground">
              {{
                result.policy.dmlAffectedRowLimitEvaluated
                  ? "Evaluated"
                  : "Runtime preview only"
              }}
            </div>
          </div>
        </div>

        <div
          v-if="result.failure"
          class="rounded-lg border border-red-300 bg-red-50 p-4 text-sm dark:border-red-900 dark:bg-red-950/30"
        >
          <div class="font-medium text-red-800 dark:text-red-200">
            {{ result.failure.stage }} · {{ result.failure.code }}
          </div>
          <p class="mt-1 text-red-700 dark:text-red-300">{{ result.failure.message }}</p>
          <div v-if="result.failure.diagnostics.length" class="mt-3 space-y-2">
            <div
              v-for="diagnostic in result.failure.diagnostics"
              :key="`${diagnostic.code}-${diagnostic.start ?? 'none'}`"
              class="rounded border border-red-200/80 bg-background/70 p-2 text-xs dark:border-red-900"
            >
              <div class="font-medium">
                {{ diagnostic.stage }} / {{ diagnostic.category }} · {{ diagnostic.code }}
              </div>
              <div class="mt-1">{{ diagnostic.message }}</div>
              <div v-if="diagnosticLocation(submitted.sql, diagnostic, result.statementType)" class="mt-2 text-muted-foreground">
                Line {{ diagnosticLocation(submitted.sql, diagnostic, result.statementType)?.line }}, column {{ diagnosticLocation(submitted.sql, diagnostic, result.statementType)?.column }} · UTF-16 span {{ diagnostic.start }}..{{ diagnosticLocation(submitted.sql, diagnostic, result.statementType)?.end }}
                <pre class="mt-1 max-h-32 overflow-auto whitespace-pre-wrap rounded bg-background p-2">{{ diagnosticLocation(submitted.sql, diagnostic, result.statementType)?.text || "(zero-length span)" }}</pre>
              </div>
              <p v-else-if="diagnostic.start != null" class="mt-1 text-muted-foreground">Reported UTF-16 offset {{ diagnostic.start }}..{{ diagnostic.end ?? "unknown" }}. {{ result.statementType === "DML" ? "DML batch spans may be statement-relative; an exact original SQL location is not available." : "Source location unavailable for this diagnostic." }}</p>
            </div>
          </div>
        </div>

        <SqlCompilerEvidence v-if="result.failure?.evidence" :key="result.failure.evidence.evidenceFingerprint" :evidence="result.failure.evidence" />
        <div v-if="result.statementType === 'DML' && !result.policy.dmlAffectedRowLimitEvaluated" class="rounded-lg border border-amber-300 bg-amber-50 p-3 text-sm text-amber-900 dark:border-amber-900 dark:bg-amber-950/30 dark:text-amber-100">
          The compiler can prove DML syntax, capability, predicate policy, and table scope here. The
          affected-row limit requires the real preview row set, so it is intentionally not evaluated
          by this compile-only simulator.
        </div>

        <div v-for="statement in result.statements" :key="statement.index" class="rounded-lg border">
          <div class="flex flex-wrap items-center justify-between gap-2 border-b px-4 py-3">
            <div class="font-medium">Statement {{ statement.index }} · {{ statement.kind }}</div>
            <Badge variant="outline">{{ statement.returnsRows ? "Returns rows" : "No row result" }}</Badge>
          </div>
          <div class="space-y-4 p-4">
            <div class="text-xs break-all text-muted-foreground">Plan fingerprint: {{ statement.planFingerprint || "Not recorded" }}</div>
            <div>
              <div class="mb-2 text-xs font-medium uppercase tracking-wide text-muted-foreground">
                Rendered target SQL
              </div>
              <pre class="overflow-x-auto rounded-md bg-muted p-3 text-xs"><code>{{ statement.renderedSql }}</code></pre>
            </div>

            <div v-if="statement.parameters.length">
              <div class="mb-2 text-xs font-medium uppercase tracking-wide text-muted-foreground">
                Parameters · JSON display (large numeric values may lose precision)
              </div>
              <div class="grid gap-2 sm:grid-cols-2 xl:grid-cols-3">
                <div
                  v-for="parameter in statement.parameters"
                  :key="parameter.name"
                  class="rounded-md border px-3 py-2 font-mono text-xs"
                >
                  {{ parameter.name }} = {{ formatParameterValue(parameter.value) }}
                </div>
              </div>
            </div>

            <div v-if="statement.queryFacts" class="grid gap-3 md:grid-cols-3">
              <div class="rounded-md border p-3 md:col-span-2">
                <div class="text-xs text-muted-foreground">Referenced tables</div>
                <div class="mt-1 text-sm">
                  {{ statement.queryFacts.referencedTables.join(", ") || "None" }}
                </div>
              </div>
              <div class="rounded-md border p-3">
                <div class="text-xs text-muted-foreground">Query shape</div>
                <div class="mt-1 text-sm">
                  CTE {{ statement.queryFacts.containsCte ? "yes" : "no" }} · Subquery
                  {{ statement.queryFacts.containsSubquery ? "yes" : "no" }}
                </div>
              </div>
            </div>

            <SqlCompilerEvidence v-if="statement.evidence" :key="statement.evidence.evidenceFingerprint" :evidence="statement.evidence" />
            <p v-else class="text-xs text-muted-foreground">No compiler evidence returned for this statement.</p>
          </div>
        </div>
      </div>
    </CardContent>
  </Card>
</template>
