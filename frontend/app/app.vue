<script setup lang="ts">
import { Toaster } from '@/components/ui/sonner'
import { mountedPath } from '@/lib/mountPath'
useHead({
  meta: [{ name: 'hs-sql-agent-base', content: mountedPath('/') }],
  link: [{ rel: 'icon', href: mountedPath('/favicon.svg') }],
})
</script>
<template>
  <NuxtLayout>
    <NuxtPage />
    <Toaster position="top-center" />
  </NuxtLayout>
</template>
