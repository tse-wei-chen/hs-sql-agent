<script setup lang="ts">
import { computed, onMounted, ref } from "vue";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import DatabaseSchemaExplorer from "@/components/runtime/DatabaseSchemaExplorer.vue";
import { getDbManagement, type DbManagement } from "@/api/db-management";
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
      <DatabaseSchemaExplorer :key="database.id" :database-id="database.id" />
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
