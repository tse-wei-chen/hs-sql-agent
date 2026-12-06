<script setup lang="ts">
import { Button } from "@/components/ui/button";
import { ShieldX } from "@lucide/vue";
import { hostSessionMode } from "@/lib/hostAdminSession";
</script>

<template>
  <div class="flex min-h-screen items-center justify-center bg-background">
    <div class="flex flex-col items-center gap-4 text-center">
      <ShieldX class="size-16 text-muted-foreground" />
      <h1 class="text-4xl font-bold">403</h1>
      <p v-if="hostSessionMode" class="max-w-md text-muted-foreground">The host session is unavailable or does not grant access to this page. Sign in through the host application, then reload the console.</p>
      <p v-else class="text-muted-foreground">You don't have permission to access this page.</p>
      <Button v-if="hostSessionMode" as-child><NuxtLink to="/">Check host access</NuxtLink></Button>
      <Button v-else as-child>
        <NuxtLink to="/login">Back to Login</NuxtLink>
      </Button>
    </div>
  </div>
</template>
