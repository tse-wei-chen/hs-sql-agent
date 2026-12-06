<script setup lang="ts">
import { ref } from "vue";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { getSchemas, getTables, getColumns } from "@/api/db-management";

const props = defineProps<{ databaseId: number }>();
const schemas = ref<string[]>([]);
const tables = ref<string[]>([]);
const columns = ref<Awaited<ReturnType<typeof getColumns>>>([]);
const selectedSchema = ref("");
const selectedTable = ref("");
const browsing = ref(false);
const schemaLoaded = ref(false);
const schemaError = ref("");

const loadTables = async () => {
  
  selectedTable.value = "";
  tables.value = [];
  columns.value = [];
  try {
    tables.value = await getTables(props.databaseId, selectedSchema.value);
  } catch {
    schemaError.value = "Tables could not be loaded. Check the saved connection and database permissions.";
  }
};

const browse = async () => {
  
  browsing.value = true;
  schemaLoaded.value = false;
  schemaError.value = "";
  schemas.value = [];
  tables.value = [];
  columns.value = [];
  selectedSchema.value = "";
  selectedTable.value = "";
  try {
    const result = await getSchemas(props.databaseId);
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
  
  columns.value = [];
  schemaError.value = "";
  if (!selectedTable.value) return;
  browsing.value = true;
  try {
    columns.value = await getColumns(props.databaseId, selectedTable.value, selectedSchema.value);
  } catch {
    schemaError.value = "Columns could not be loaded. Select a table again or refresh the schema.";
  } finally {
    browsing.value = false;
  }
};
</script>

<template>
  <Card>
    <CardHeader>
      <CardTitle>Schema Explorer</CardTitle>
      <CardDescription>Inspect physical metadata using the saved connection. This is not an MCP key permission test.</CardDescription>
    </CardHeader>
    <CardContent class="space-y-4">
      <Button type="button" variant="outline" :disabled="browsing" @click="browse">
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
</template>
