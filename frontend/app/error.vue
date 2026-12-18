<script setup lang="ts">
import type { NuxtError } from "#app"

defineProps<{ error: NuxtError }>()

function retry() {
  window.location.reload()
}
</script>

<template>
  <main class="grid min-h-screen place-items-center px-6 text-center">
    <section>
      <h1 class="text-2xl font-semibold">
        {{ error.statusCode }} · {{ error.statusMessage || "Unable to load this page" }}
      </h1>
      <button type="button" class="mt-6 rounded-md bg-primary px-5 py-2 text-primary-foreground" @click="retry">
        Try again
      </button>
    </section>
  </main>
</template>
