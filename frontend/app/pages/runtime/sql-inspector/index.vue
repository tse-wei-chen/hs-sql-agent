<script setup lang="ts">
import SqlExplainSimulator from "@/components/runtime/SqlExplainSimulator.vue";

definePageMeta({
  layout: "default",
  permission: "/runtime/security.view",
  key: route => route.fullPath,
});

const route = useRoute();
</script>

<template>
  <div class="space-y-4">
    <SqlExplainSimulator :database-context="route.query.databaseId" />
  </div>
</template>
