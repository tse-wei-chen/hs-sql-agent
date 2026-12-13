<script setup lang="ts">
import { computed, onMounted, ref } from "vue";
import {
  getMcpClientConfig,
  listMcpKeys,
  getRuntimeAudit,
  getRuntimeAuditDailySummary,
} from "@/api/runtime";
import {
  getRuntimeDoctor,
  type RuntimeDoctorResponse,
} from "@/api/doctor";
import { listDbManagements, type DbManagement } from "@/api/db-management";
import type { AuditDailySummaryItem } from "@/api/runtime";
import type { ChartConfig } from "@/components/ui/chart";
import { buildSystemReadinessSteps, resolveFirstRunKeyState } from "@/lib/systemReadiness";
import {
  Card,
  CardContent,
  CardDescription,
  CardHeader,
  CardTitle,
} from "@/components/ui/card";
import { Button } from "@/components/ui/button";
import {
  ChartContainer,
  ChartCrosshair,
  ChartTooltip,
  ChartTooltipContent,
  componentToString,
} from "@/components/ui/chart";
import {
  VisAxis,
  VisGroupedBar,
  VisXYContainer,
  VisDonut,
  VisSingleContainer,
} from "@unovis/vue";
import { Donut } from "@unovis/ts";

definePageMeta({
  layout: "default",
  permission: "/home.view",
});

interface McpKeyItem {
  id: number;
  name: string;
  keyPrefix: string;
  isActive: boolean;
  isExpired: boolean;
  dbManagementId?: number | null;
  isExpiringSoon: boolean;
  expiresAt?: string | null;
  createdAt?: string | null;
  lastUsedAt?: string | null;
  sqlProvider?: string | null;
  hasSqlConnectionStringOverride?: boolean;
  permitLimitOverride?: number | null;
  windowSecondsOverride?: number | null;
  queueLimitOverride?: number | null;
}

interface AuditItem {
  id: number;
  actorType: string;
  actorId?: string | null;
  action: string;
  target: string;
  detail?: string | null;
  result: string;
  createdAt: string;
}

const loading = ref(true);
const dashboardError = ref(false);
const { $can } = useNuxtApp();
const canViewKeys = computed(() => $can("/runtime/mcp-keys.view"));
const canViewAudit = computed(() => $can("/runtime/audit.view"));
const canViewDatabases = computed(() => $can("/runtime/db-management.view"));
const canViewCustomTools = computed(() => $can("/runtime/custom-tools.view"));
const canViewOperability = computed(() => $can("/runtime/operability.view"));
const canCreateDatabase = computed(() => $can("/runtime/db-management.create"));
const canCreateKey = computed(() => $can("/runtime/mcp-keys.create"));
const keys = ref<McpKeyItem[]>([]);
const dbManagements = ref<DbManagement[]>([]);
const recentAudits = ref<AuditItem[]>([]);
const dailySummary = ref<AuditDailySummaryItem[]>([]);
const runtimeDoctor = ref<RuntimeDoctorResponse | null>(null);
const mcpEndpoint = ref("");
type AuditDailySummaryData = (typeof dailySummary.value)[number];

const activeKeyCount = computed(
  () => keys.value.filter((key) => key.isActive).length,
);
const revokedKeyCount = computed(
  () => keys.value.length - activeKeyCount.value,
);
const expiringSoonKeys = computed(() =>
  keys.value.filter((key) => key.isExpiringSoon),
);
const failAuditCount = computed(
  () =>
    recentAudits.value.filter((item) => item.result.toLowerCase() !== "success")
      .length,
);
const successAuditCount = computed(
  () => recentAudits.value.length - failAuditCount.value,
);
const latestEventAt = computed(() => recentAudits.value[0]?.createdAt || null);
const firstRunKeyState = computed(() =>
  resolveFirstRunKeyState(keys.value, dbManagements.value.map(db => db.id)),
);
const canShowReadiness = computed(
  () => canViewKeys.value && canViewDatabases.value,
);
const readinessSteps = computed(() =>
  buildSystemReadinessSteps({
    includeConfiguration: canViewOperability.value,
    doctor: runtimeDoctor.value,
    databaseCount: dbManagements.value.length,
    singleDatabaseId: dbManagements.value.length === 1 ? dbManagements.value[0]?.id : undefined,
    canCreateDatabase: canCreateDatabase.value,
    canCreateKey: canCreateKey.value,
    mcpEndpoint: mcpEndpoint.value,
    ...firstRunKeyState.value,
  }),
);
const readinessCompleteCount = computed(
  () => readinessSteps.value.filter((step) => step.complete).length,
);
const nextReadinessStep = computed(() => readinessSteps.value.find(step => !step.complete));

const keyStatusChartData = computed(() => [
  {
    status: "active",
    active: activeKeyCount.value,
  },
  {
    status: "revoked",
    revoked: revokedKeyCount.value,
  },
]);

const keyStatusChartConfig = {
  active: {
    label: "Active",
    color: "var(--color-emerald-700)",
  },
  revoked: {
    label: "Revoked",
    color: "var(--color-rose-700)",
  },
} satisfies ChartConfig;

const auditTrendChartConfig = {
  success: {
    label: "Success",
    color: "var(--color-emerald-700)",
  },
  failed: {
    label: "Failed",
    color: "var(--color-rose-700)",
  },
} satisfies ChartConfig;

const formatTime = (value?: string | null) => {
  if (!value) return "N/A";
  return new Date(value).toLocaleString();
};

const loadDashboard = async () => {
  loading.value = true;
  dashboardError.value = false;
  try {
    const [
      keyResult,
      dbResult,
      latestAuditResult,
      dailySummaryResult,
      doctorResult,
      clientConfig,
    ] = await Promise.all([
      canViewKeys.value ? listMcpKeys() : Promise.resolve([]),
      canViewDatabases.value ? listDbManagements() : Promise.resolve([]),
      canViewAudit.value
        ? getRuntimeAudit(1, 8)
        : Promise.resolve({ items: [] }),
      canViewAudit.value
        ? getRuntimeAuditDailySummary(7)
        : Promise.resolve({ items: [] }),
      canViewOperability.value
        ? getRuntimeDoctor().catch(() => null)
        : Promise.resolve(null),
      canViewKeys.value
        ? getMcpClientConfig().catch(() => ({ mcpEndpoint: "" }))
        : Promise.resolve({ mcpEndpoint: "" }),
    ]);
    keys.value = keyResult || [];
    dbManagements.value = dbResult || [];
    recentAudits.value = latestAuditResult?.items || [];
    runtimeDoctor.value = doctorResult;
    mcpEndpoint.value = clientConfig?.mcpEndpoint || "";
    dailySummary.value =
      dailySummaryResult?.items.map((item: any) => ({
        day: new Date(item.day).getTime(),
        success: item.successCount || 0,
        failed: item.failedCount || 0,
      })) || [];
  } catch {
    dashboardError.value = true;
  } finally {
    loading.value = false;
  }
};

onMounted(loadDashboard);
</script>

<template>
  <div class="space-y-4">
    <div
      class="rounded-xl border bg-gradient-to-r from-sky-100 via-cyan-50 to-emerald-100 p-4 dark:border-slate-800 dark:from-slate-900 dark:via-slate-900 dark:to-slate-900"
    >
      <div class="flex flex-col gap-4 md:flex-row md:items-center md:justify-between">
        <div>
          <p class="text-xs font-semibold uppercase tracking-widest text-slate-600 dark:text-slate-400">
            Runtime Dashboard
          </p>
          <h1 class="text-2xl font-semibold text-slate-900 dark:text-slate-100">
            Operational Overview
          </h1>
          <p class="text-sm text-slate-700 dark:text-slate-400">
            Last event:
            {{ latestEventAt ? formatTime(latestEventAt) : "No recent events" }}
          </p>
        </div>
        <div class="flex items-center gap-2">
          <Button variant="outline" @click="loadDashboard" :disabled="loading">
            {{ loading ? "Refreshing..." : "Refresh" }}
          </Button>
          <Button v-if="canViewKeys" as-child>
            <NuxtLink to="/runtime/mcp-keys">Manage Keys</NuxtLink>
          </Button>
        </div>
      </div>
    </div>

    <NuxtLink
      v-if="canViewKeys && expiringSoonKeys.length"
      to="/runtime/mcp-keys"
      class="block rounded-lg border border-amber-300 bg-amber-50 p-4 text-sm text-amber-900 transition hover:bg-amber-100"
    >
      <div class="font-medium">
        {{ expiringSoonKeys.length }} MCP key(s) expire within 7 days
      </div>
      <div>{{ expiringSoonKeys.map((key) => key.name).join(", ") }}</div>
    </NuxtLink>

    <Card v-if="dashboardError" role="alert">
      <CardHeader>
        <CardTitle>Dashboard unavailable</CardTitle>
        <CardDescription>Setup status could not be loaded. Refresh before relying on these indicators.</CardDescription>
      </CardHeader>
      <CardContent>
        <Button variant="outline" :disabled="loading" @click="loadDashboard">Retry</Button>
      </CardContent>
    </Card>

    <Card v-if="canShowReadiness && !loading && !dashboardError && nextReadinessStep" class="border-primary/30">
      <CardHeader class="gap-2">
        <div class="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle>Get started</CardTitle>
            <CardDescription>Connect a database, issue a scoped key and connect your first MCP client.</CardDescription>
          </div>
          <div class="rounded-full border bg-muted/40 px-3 py-1 text-sm font-medium" aria-live="polite">
            {{ readinessCompleteCount }} / {{ readinessSteps.length }} setup checks complete
          </div>
        </div>
        <div
          class="h-2 overflow-hidden rounded-full bg-muted"
          role="progressbar"
          aria-label="Setup checks"
          :aria-valuenow="readinessCompleteCount"
          :aria-valuemin="0"
          :aria-valuemax="readinessSteps.length"
        >
          <div class="h-full rounded-full bg-primary" :style="{ width: (100 * readinessCompleteCount / readinessSteps.length) + '%' }" />
        </div>
      </CardHeader>
      <CardContent class="space-y-4">
        <div class="flex flex-col gap-3 rounded-lg border border-primary/30 bg-muted/30 p-4 sm:flex-row sm:items-center sm:justify-between">
          <div class="space-y-1">
            <p class="text-xs font-semibold uppercase tracking-wide text-muted-foreground">Next step</p>
            <p class="font-semibold">{{ nextReadinessStep.title }}</p>
            <p class="text-sm text-muted-foreground">{{ nextReadinessStep.description }}</p>
          </div>
          <Button as-child class="shrink-0">
            <NuxtLink :to="nextReadinessStep.to">{{ nextReadinessStep.action }}</NuxtLink>
          </Button>
        </div>
        <div class="grid gap-2 md:grid-cols-2 xl:grid-cols-5">
          <div
            v-for="(step, index) in readinessSteps"
            :key="step.id"
            class="flex flex-col gap-2 rounded-lg border p-3"
            :class="step.id === nextReadinessStep.id ? 'border-primary/40' : ''"
          >
            <div class="flex items-center gap-2">
              <span class="flex size-7 shrink-0 items-center justify-center rounded-full border text-xs font-semibold"
                :class="step.complete ? 'border-emerald-300 bg-emerald-50 text-emerald-700' : 'bg-muted text-muted-foreground'">
                {{ step.complete ? "✓" : index + 1 }}
              </span>
              <span class="text-sm font-medium">{{ step.title }}</span>
            </div>
            <p class="text-xs text-muted-foreground">{{ step.complete ? "Complete" : step.id === nextReadinessStep.id ? "Next" : "Pending" }}</p>
            <p class="flex-1 break-words text-xs text-muted-foreground">{{ step.description }}</p>
            <Button v-if="step.id !== nextReadinessStep.id" size="sm" variant="outline" as-child>
              <NuxtLink :to="step.to">{{ step.action }}</NuxtLink>
            </Button>
          </div>
        </div>
        <p class="text-xs text-muted-foreground">These checks track setup, not a successful SQL execution. Refresh after connecting your client.</p>
      </CardContent>
    </Card>

    <div class="grid gap-4 sm:grid-cols-2 xl:grid-cols-4">
      <Card v-if="canViewKeys">
        <CardHeader class="pb-2">
          <CardDescription>Total Keys</CardDescription>
          <CardTitle class="text-3xl">{{ keys.length }}</CardTitle>
        </CardHeader>
        <CardContent class="text-xs text-muted-foreground">
          Issued server access keys in current environment
        </CardContent>
      </Card>
      <Card v-if="canViewKeys">
        <CardHeader class="pb-2">
          <CardDescription>Active Keys</CardDescription>
          <CardTitle class="text-3xl text-emerald-700">{{ activeKeyCount }}</CardTitle>
        </CardHeader>
        <CardContent class="text-xs text-muted-foreground">
          Ready for MCP runtime access
        </CardContent>
      </Card>
      <Card v-if="canViewKeys">
        <CardHeader class="pb-2">
          <CardDescription>Revoked Keys</CardDescription>
          <CardTitle class="text-3xl text-destructive">{{ revokedKeyCount }}</CardTitle>
        </CardHeader>
        <CardContent class="text-xs text-muted-foreground">
          Disabled keys kept for auditability
        </CardContent>
      </Card>
      <Card v-if="canViewAudit">
        <CardHeader class="pb-2">
          <CardDescription>Recent Audit Failures</CardDescription>
          <CardTitle class="text-3xl text-rose-700">{{ failAuditCount }}</CardTitle>
        </CardHeader>
        <CardContent class="text-xs text-muted-foreground">
          Out of {{ recentAudits.length }} latest events
        </CardContent>
      </Card>
    </div>

    <div class="grid gap-4 xl:grid-cols-3">
      <Card v-if="canViewKeys || canViewAudit" class="xl:col-span-2">
        <CardHeader>
          <CardTitle>Security Signals</CardTitle>
          <CardDescription>
            Real-time status view from MCP keys and recent audit records
          </CardDescription>
        </CardHeader>
        <CardContent class="grid gap-4 md:grid-cols-2">
          <div v-if="canViewKeys" class="rounded-lg border p-3">
            <div class="mb-2 text-xs font-medium uppercase tracking-wide text-muted-foreground">
              Key Status
            </div>
            <ChartContainer :config="keyStatusChartConfig" class="h-[220px] w-full">
              <VisSingleContainer :data="keyStatusChartData">
                <VisDonut
                  :value="(d: any) => d[d.status]"
                  :arc-width="40"
                  :color="(d: any) => keyStatusChartConfig[d.status as keyof typeof keyStatusChartConfig].color"
                  :cornerRadius="5"
                  :padAngle="0.05"
                />
                <ChartTooltip
                  :triggers="{
                    [Donut.selectors.segment]: componentToString(
                      keyStatusChartConfig,
                      ChartTooltipContent,
                      { hideLabel: true },
                    )!,
                  }"
                />
              </VisSingleContainer>
            </ChartContainer>
          </div>

          <div v-if="canViewAudit" class="rounded-lg border p-3">
            <div class="mb-2 text-xs font-medium uppercase tracking-wide text-muted-foreground">
              7-Day Daily Outcomes
            </div>
            <div class="relative h-[220px] w-full">
              <div
                v-if="loading"
                class="absolute inset-0 z-10 flex items-center justify-center bg-background/50 text-sm"
              >
                Loading...
              </div>
              <ChartContainer :config="auditTrendChartConfig" class="aspect-auto h-[250px] w-full" cursor>
                <VisXYContainer :data="dailySummary" :margin="{ left: -24 }" :y-domain="[0, undefined]">
                  <VisGroupedBar
                    :x="(d: AuditDailySummaryData) => d.day"
                    :y="[
                      (d: AuditDailySummaryData) => d.success,
                      (d: AuditDailySummaryData) => d.failed,
                    ]"
                    :color="[
                      auditTrendChartConfig.success.color,
                      auditTrendChartConfig.failed.color,
                    ]"
                    :group-padding="0.2"
                    :bar-padding="0.1"
                    :rounded-corners="4"
                  />
                  <VisAxis
                    type="x"
                    :x="(d: AuditDailySummaryData) => d.day"
                    :tick-line="false"
                    :domain-line="false"
                    :grid-line="false"
                    :tick-format="(d: number) => new Date(d).toLocaleDateString('en-US', { month: 'short', day: 'numeric' })"
                  />
                  <VisAxis type="y" :num-ticks="3" :tick-line="false" :domain-line="false" />
                  <ChartTooltip />
                  <ChartCrosshair
                    :x="(d: AuditDailySummaryData) => d.day"
                    :y="[
                      (d: AuditDailySummaryData) => d.success,
                      (d: AuditDailySummaryData) => d.failed,
                    ]"
                    :template="componentToString(
                      auditTrendChartConfig,
                      ChartTooltipContent,
                      {
                        labelFormatter(d) {
                          return new Date(d).toLocaleDateString('en-US', {
                            month: 'short',
                            day: 'numeric',
                            year: 'numeric',
                          });
                        },
                      },
                    )"
                    :color="auditTrendChartConfig.success.color"
                  />
                </VisXYContainer>
              </ChartContainer>
            </div>
          </div>
        </CardContent>
      </Card>

      <Card v-if="canViewAudit">
        <CardHeader class="flex flex-row items-start justify-between gap-3">
          <div>
            <CardTitle>Recent Audit Events</CardTitle>
            <CardDescription>
              Latest runtime operations and security activities
            </CardDescription>
          </div>
          <Button variant="outline" size="sm" as-child>
            <NuxtLink to="/runtime/audit">View all</NuxtLink>
          </Button>
        </CardHeader>
        <CardContent>
          <div v-if="loading" class="py-6 text-sm text-muted-foreground">
            Loading dashboard data...
          </div>
          <div v-else-if="recentAudits.length === 0" class="py-6 text-sm text-muted-foreground">
            No audit events yet.
          </div>
          <div v-else class="max-h-[420px] space-y-2 overflow-y-auto pr-1">
            <div v-for="item in recentAudits" :key="item.id" class="rounded-lg border p-3">
              <div class="flex flex-wrap items-center gap-2">
                <span class="text-sm font-medium">{{ item.action }}</span>
                <span
                  class="rounded-full px-2 py-0.5 text-xs"
                  :class="item.result.toLowerCase() === 'success'
                    ? 'bg-emerald-100 text-emerald-700'
                    : 'bg-rose-100 text-rose-700'"
                >
                  {{ item.result }}
                </span>
              </div>
              <div class="text-xs text-muted-foreground">
                target: {{ item.target }} | actor: {{ item.actorType }} {{ item.actorId || "" }}
              </div>
              <div class="text-xs text-muted-foreground">
                {{ formatTime(item.createdAt) }}
              </div>
            </div>
          </div>
        </CardContent>
      </Card>
    </div>

    <div v-if="canViewKeys || canViewAudit || canViewDatabases || canViewCustomTools" class="grid gap-4 xl:grid-cols-3">
      <Card class="xl:col-span-1 xl:col-start-3">
        <CardHeader>
          <CardTitle>Quick Actions</CardTitle>
          <CardDescription>Continue with a database, tool, connection or audit task.</CardDescription>
        </CardHeader>
        <CardContent class="space-y-3">
          <NuxtLink v-if="canViewDatabases" to="/runtime/db-management"
            class="block rounded-lg border p-3 text-sm transition hover:bg-muted">
            <div class="font-medium">Databases</div>
            <div class="text-xs text-muted-foreground">Register and manage database connections</div>
          </NuxtLink>
          <NuxtLink v-if="canViewCustomTools" to="/runtime/custom-tools"
            class="block rounded-lg border p-3 text-sm transition hover:bg-muted">
            <div class="font-medium">Custom Tools</div>
            <div class="text-xs text-muted-foreground">Create, test and publish reusable SQL tools</div>
          </NuxtLink>
          <NuxtLink
            v-if="canViewKeys"
            class="block rounded-lg border border-sky-200 bg-sky-50 p-3 text-sm transition hover:bg-sky-100"
            to="/runtime/mcp-keys"
          >
            <div class="font-medium text-sky-900">MCP Keys</div>
            <div class="text-xs text-sky-700">
              Issue, revoke, and configure tool restrictions
            </div>
          </NuxtLink>
          <NuxtLink
            v-if="canViewAudit"
            class="block rounded-lg border border-emerald-200 bg-emerald-50 p-3 text-sm transition hover:bg-emerald-100"
            to="/runtime/audit"
          >
            <div class="font-medium text-emerald-900">Audit Logs</div>
            <div class="text-xs text-emerald-700">
              Inspect operation history and security events
            </div>
          </NuxtLink>
          <div
            v-if="canViewAudit"
            class="rounded-lg border bg-muted/40 p-3 text-xs text-muted-foreground"
          >
            Success events in latest batch: {{ successAuditCount }} /
            {{ recentAudits.length }}
          </div>
        </CardContent>
      </Card>
    </div>

    <Card v-if="!canViewKeys && !canViewAudit">
      <CardHeader>
        <CardTitle>No operational data access</CardTitle>
        <CardDescription>
          Your role can open the overview, but it does not have permission to
          view MCP keys or audit events.
        </CardDescription>
      </CardHeader>
    </Card>
  </div>
</template>
