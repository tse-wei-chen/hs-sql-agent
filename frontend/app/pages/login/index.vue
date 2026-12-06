<script setup lang="ts">
import { mountedPath } from "@/lib/mountPath";
import LoginForm from "@/components/LoginForm.vue";

definePageMeta({
  layout: "auth",
});
</script>
<template>
  <div class="relative grid min-h-svh lg:grid-cols-2">
    <div class="absolute inset-0 z-0">
      <div class="h-full w-full bg-cover bg-center dark:brightness-[0.2] dark:grayscale"
        :style="{ backgroundImage: 'url(' + mountedPath('/hs-background.webp') + ')' }" aria-hidden="true"></div>
    </div>

    <div class="relative z-10 flex flex-col gap-4 p-6 md:p-10">
      <div class="flex justify-center gap-2 md:justify-start">
        <a href="#" class="flex items-center gap-2 font-medium">
          <div class="bg-primary text-primary-foreground flex size-6 items-center justify-center rounded-md">
            <img :src="mountedPath('/favicon.svg')" alt="hs-sql-agent" class="size-6" />
          </div>
          hs-sql-agent.
        </a>
      </div>
      <div class="flex flex-1 items-center justify-center">
        <div class="w-full max-w-xs">
          <LoginForm />
        </div>
      </div>
    </div>

    <div class="hidden lg:block"></div>
  </div>
</template>
