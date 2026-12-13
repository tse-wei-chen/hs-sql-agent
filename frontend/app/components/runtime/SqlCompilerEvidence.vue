<script setup lang="ts">
import { computed, ref } from "vue";
import type { SqlExplainEvidence } from "@/api/security";
import { filterCapabilityEvidence } from "@/lib/sqlExplainPresentation";
import { Input } from "@/components/ui/input";

const props = defineProps<{ evidence: SqlExplainEvidence }>();
const search = ref("");
const status = ref("All");
const sides = computed(() => [
  { label: "Source", profile: props.evidence.sourceProfile, entries: props.evidence.sourceCapabilities },
  { label: "Target", profile: props.evidence.targetProfile, entries: props.evidence.targetCapabilities },
]);
const statuses = computed(() => ["All", ...new Set(sides.value.flatMap(side => side.entries.map(entry => entry.status)))]);
</script>

<template>
  <div class="space-y-4 rounded-md border p-3 text-sm">
    <h4 class="font-medium">Compiler evidence</h4>
    <div class="grid gap-3 sm:grid-cols-2">
      <div><span class="text-muted-foreground">Verdict:</span> {{ evidence.verdict }}</div>
      <div><span class="text-muted-foreground">Decision:</span> {{ evidence.decisionBoundary }} / {{ evidence.decisionCode }}</div>
      <div><span class="text-muted-foreground">Evidence schema:</span> {{ evidence.schemaVersion }}</div>
      <div><span class="text-muted-foreground">Capability matrix:</span> {{ evidence.capabilityMatrixVersion }}</div>
      <div class="sm:col-span-2 break-all"><span class="text-muted-foreground">Evidence fingerprint:</span> <code>{{ evidence.evidenceFingerprint }}</code></div>
      <div v-if="evidence.planFingerprint" class="sm:col-span-2 break-all"><span class="text-muted-foreground">Plan fingerprint:</span> <code>{{ evidence.planFingerprint }}</code></div>
    </div>
    <div class="grid gap-3 lg:grid-cols-2">
      <div v-for="side in sides" :key="side.label" class="rounded-md border p-3 space-y-2">
        <h5 class="font-medium">{{ side.label }} profile · {{ side.profile.provider }}</h5>
        <p>Server version: {{ side.profile.serverVersion ?? "Not recorded" }}</p>
        <p>Compatibility level: {{ side.profile.compatibilityLevel ?? "Not recorded" }}</p>
        <p>Session modes: {{ side.profile.sessionModes.join(", ") || "None recorded" }}</p>
        <div v-for="setting in side.profile.sessionSettings" :key="setting.name" class="break-all text-xs">{{ setting.name }} = {{ setting.value }}</div>
      </div>
    </div>
    <details class="rounded-md border p-3">
      <summary class="cursor-pointer font-medium">Policy and assurances</summary>
      <div class="mt-3 space-y-2 text-xs">
        <p class="break-all">Policy version: {{ evidence.policy.policyVersion }}</p>
        <p>Query row cap: {{ evidence.policy.queryMaxRows }}</p>
        <p>UPDATE predicate required: {{ evidence.policy.requireUpdatePredicate ? "Yes" : "No" }}</p>
        <p>DELETE predicate required: {{ evidence.policy.requireDeletePredicate ? "Yes" : "No" }}</p>
        <p>Recorded allowed tables: {{ evidence.policy.allowedTables.join(", ") || "None recorded" }}</p>
        <p v-if="!evidence.assurances.length" class="text-muted-foreground">No assurance evidence recorded.</p>
        <div v-for="(assurance, index) in evidence.assurances" :key="index" class="rounded-md bg-muted p-2">
          <p class="font-medium">{{ assurance.kind }}</p>
          <p v-for="(detail, detailIndex) in assurance.details" :key="detailIndex" class="break-all">{{ detail.name }}: {{ detail.value }}</p>
        </div>
      </div>
    </details>
    <details class="rounded-md border p-3">
      <summary class="cursor-pointer font-medium">Provider capability matrix</summary>
      <p class="my-2 text-xs text-muted-foreground">These entries describe source and target provider/profile capabilities. They are not a trace of features used or stages passed by this statement.</p>
      <div class="grid gap-2 sm:grid-cols-2">
        <Input v-model="search" aria-label="Filter capability evidence" placeholder="Search capability, category or detail" />
        <select v-model="status" aria-label="Capability status" class="h-9 rounded-md border bg-background px-2">
          <option v-for="option in statuses" :key="option">{{ option }}</option>
        </select>
      </div>
      <div class="mt-3 grid gap-3 lg:grid-cols-2">
        <div v-for="side in sides" :key="side.label" class="space-y-2">
          <h5 class="font-medium">{{ side.label }} · {{ filterCapabilityEvidence(side.entries, search, status).length }} / {{ side.entries.length }}</h5>
          <div class="max-h-80 overflow-auto space-y-2">
            <p v-if="!filterCapabilityEvidence(side.entries, search, status).length" class="text-xs text-muted-foreground">No matching capability evidence.</p>
            <div v-for="(entry, index) in filterCapabilityEvidence(side.entries, search, status)" :key="index" class="rounded border p-2 text-xs">
              <p class="font-medium break-all">{{ entry.id }} · {{ entry.status }}</p>
              <p>{{ entry.category }} — {{ entry.detail }}</p>
            </div>
          </div>
        </div>
      </div>
    </details>
  </div>
</template>
