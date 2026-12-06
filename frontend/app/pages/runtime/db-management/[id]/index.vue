<script setup lang="ts">
import { computed, onMounted, ref } from "vue";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { getDbManagement, getSchemas, getTables, getColumns, type DbManagement } from "@/api/db-management";
import { testDbConnection } from "@/api/runtime";
import { buildDatabaseTasks, parseDatabaseContextId } from "@/lib/databaseContext";

definePageMeta({
  layout: "default",
  permission: "/runtime/db-management.view",
  key: route => route.path,
});

const route = useRoute();
const { $can } = useNuxtApp();
const databaseId = parseDatabaseContextId(route.params.id);
const database = ref<DbManagement | null>(null);
const loading = ref(true);
const loadError = ref("");
const tasks = computed(() => database.value ? buildDatabaseTasks(database.value.id, $can) : []);
const canTest = computed(() => $can([
  "/runtime/mcp-keys.create",
  "/runtime/db-management.create",
  "/runtime/db-management.edit",
]));
const testing = ref(false);
const testStatus = ref<"passed" | "failed" | null>(null);
const schemas = ref<string[]>([]);
const tables = ref<string[]>([]);
const columns = ref<Awaited<ReturnType<typeof getColumns>>>([]);
const selectedSchema = ref("");
const selectedTable = ref("");
const browsing = ref(false);
const schemaLoaded = ref(false);
const schemaError = ref("");

const loadTables = async () => {
  if (databaseId === null) return;
  selectedTable.value = "";
  tables.value = [];
  columns.value = [];
  try {
    tables.value = await getTables(databaseId, selectedSchema.value);
  } catch {
    schemaError.value = "Tables could not be loaded. Check the saved connection and database permissions.";
  }
};

const browse = async () => {
  if (databaseId === null || !database.value) return;
  browsing.value = true;
  schemaLoaded.value = false;
  schemaError.value = "";
  schemas.value = [];
  tables.value = [];
  columns.value = [];
  selectedSchema.value = "";
  selectedTable.value = "";
  try {
    const result = await getSchemas(databaseId);
    schemas.value = result.length ? result : [""];
    selectedSchema.value = schemas.value[0] ?? "";
    schemaLoaded.value = true;
    await loadTables();
  } catch {
    schemaError.value = "Schemas could not be loaded. Check the saved connection and database permissions.";
  } finally {
    browsing.value = false;
  }
};

const changeSchema = async () => {
  browsing.value = true;
  schemaError.value = "";
  try {
    await loadTables();
  } finally {
    browsing.value = false;
  }
};

const changeTable = async () => {
  if (databaseId === null) return;
  columns.value = [];
  schemaError.value = "";
  if (!selectedTable.value) return;
  browsing.value = true;
  try {
    columns.value = await getColumns(databaseId, selectedTable.value, selectedSchema.value);
  } catch {
    schemaError.value = "Columns could not be loaded. Select a table again or refresh the schema.";
  } finally {
    browsing.value = false;
  }
};

const testConnection = async () => {
  if (databaseId === null || !database.value || !canTest.value) return;
  testing.value = true;
  testStatus.value = null;
  try {
    const result = await testDbConnection({ dbSettingMode: 0, dbManagementId: databaseId });
    testStatus.value = result.success ? "passed" : "failed";
  } catch {
    testStatus.value = "failed";
  } finally {
    testing.value = false;
  }
};

const load = async () => {
  loading.value = true;
  loadError.value = "";
  database.value = null;
  if (databaseId === null) {
    loadError.value = "Invalid database ID.";
    loading.value = false;
    return;
  }
  try {
    database.value = await getDbManagement(databaseId);
  } catch {
    loadError.value = "Database not available. It may have been removed, or you may not have access.";
  } finally {
    loading.value = false;
  }
};

onMounted(load);
</script>

<template>
  <div class="space-y-6">
    <Button variant="outline" as-child>
      <NuxtLink to="/runtime/db-management">Back to databases</NuxtLink>
    </Button>
    <p v-if="loading" role="status" class="text-sm text-muted-foreground">Loading database...</p>
    <Card v-else-if="loadError" role="alert">
      <CardHeader>
        <CardTitle>Database unavailable</CardTitle>
        <CardDescription>{{ loadError }}</CardDescription>
      </CardHeader>
      <CardContent>
        <Button v-if="databaseId !== null" variant="outline" @click="load">Retry</Button>
      </CardContent>
    </Card>
    <template v-else-if="database">
      <Card>
        <CardHeader>
          <CardTitle>{{ database.name }}</CardTitle>
          <CardDescription>{{ database.sqlProvider || "Unknown provider" }} · Connection #{{ database.id }}</CardDescription>
        </CardHeader>
        <CardContent class="space-y-3">
          <p class="text-sm text-muted-foreground">
            {{ database.isBootstrapManaged ? "Bootstrap-managed connection. Configuration is managed outside the Admin UI." : "Registered connection. Registration does not prove database connectivity." }}
          </p>
          <div v-if="canTest" class="flex flex-wrap items-center gap-3">
            <Button variant="outline" :disabled="testing" @click="testConnection">
              {{ testing ? "Testing..." : "Test saved connection" }}
            </Button>
            <p v-if="testStatus" role="status" class="text-sm" :class="testStatus === 'passed' ? 'text-emerald-700' : 'text-destructive'">
              {{ testStatus === "passed" ? "Connection test passed." : "Connection test failed. Check the saved connection settings." }}
            </p>
          </div>
        </CardContent>
      </Card>
      <Card>
        <CardHeader>
          <CardTitle>Schema Explorer</CardTitle>
          <CardDescription>Inspect physical metadata using the saved connection. This is not an MCP key permission test.</CardDescription>
        </CardHeader>
        <CardContent class="space-y-4">
          <Button variant="outline" :disabled="browsing" @click="browse">
            {{ browsing ? "Loading metadata..." : schemaLoaded ? "Refresh schema" : "Explore schema" }}
          </Button>
          <p v-if="schemaError" role="alert" class="text-sm text-destructive">{{ schemaError }}</p>
          <div v-if="schemaLoaded" class="grid gap-4 sm:grid-cols-2">
            <label class="grid gap-2 text-sm">
              Schema
              <select v-model="selectedSchema" :disabled="browsing" class="h-9 rounded-md border bg-background px-3" @change="changeSchema">
                <option v-for="schema in schemas" :key="schema" :value="schema">{{ schema || "(default)" }}</option>
              </select>
            </label>
            <label class="grid gap-2 text-sm">
              Table
              <select v-model="selectedTable" :disabled="browsing || !tables.length" class="h-9 rounded-md border bg-background px-3" @change="changeTable">
                <option value="">Select a table</option>
                <option v-for="table in tables" :key="table" :value="table">{{ table }}</option>
              </select>
            </label>
          </div>
          <p v-if="schemaLoaded && !browsing && !schemaError && !tables.length" class="text-sm text-muted-foreground">No tables returned for this schema.</p>
          <div v-if="selectedTable && !browsing && !schemaError" class="overflow-x-auto">
            <table class="w-full text-left text-sm">
              <thead class="border-b"><tr><th class="p-2">Column</th><th class="p-2">Database type</th></tr></thead>
              <tbody>
                <tr v-for="column in columns" :key="column.column" class="border-b">
                  <td class="p-2 font-mono">{{ column.column }}</td><td class="p-2">{{ column.type }}</td>
                </tr>
              </tbody>
            </table>
            <p v-if="!columns.length" class="p-2 text-sm text-muted-foreground">No columns returned.</p>
          </div>
        </CardContent>
      </Card>
      <Card v-if="tasks.length">
        <CardHeader>
          <CardTitle>Related tasks</CardTitle>
          <CardDescription>Continue with this database in the existing management pages.</CardDescription>
        </CardHeader>
        <CardContent class="grid gap-3 sm:grid-cols-2">
          <NuxtLink v-for="task in tasks" :key="task.to" :to="task.to" class="rounded-lg border p-4 transition hover:bg-muted focus-visible:ring-2">
            <span class="font-medium">{{ task.title }} →</span>
            <p class="mt-1 text-sm text-muted-foreground">{{ task.description }}</p>
          </NuxtLink>
        </CardContent>
      </Card>
    </template>
  </div>
</template>
