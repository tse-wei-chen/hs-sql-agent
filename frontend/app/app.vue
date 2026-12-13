<script setup lang="ts">
import { Toaster } from '@/components/ui/sonner'
import { mountedPath } from '@/lib/mountPath'
import { hostSessionMode } from '@/lib/hostAdminSession'
useHead({
  meta: [{ name: 'hs-sql-agent-base', content: mountedPath('/') }, ...(hostSessionMode ? [{ name: 'hs-sql-agent-auth', content: 'host' }] : [])],
  link: [{ rel: 'icon', href: mountedPath('/favicon.svg') }],
})
</script>
<template>
  <NuxtLayout>
    <NuxtPage />
    <Toaster position="top-center" />
  </NuxtLayout>
</template>
