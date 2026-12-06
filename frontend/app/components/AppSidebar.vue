<script setup lang="ts">
import { Command } from "@lucide/vue";
import NavUser from "@/components/NavUser.vue";
import { Permissions } from "@/lib/permissions";
import { buildAdminNavigation, isAdminNavigationActive } from "@/lib/adminNavigation";
import { useAuthStore } from "@/stores/auth";
import { hostEntryRoute, hostSessionMode } from "@/lib/hostAdminSession";
import {
  Sidebar,
  SidebarContent,
  SidebarFooter,
  SidebarHeader,
  SidebarMenu,
  SidebarMenuButton,
  SidebarMenuItem,
  SidebarGroup,
  SidebarGroupContent,
  SidebarGroupLabel,
  useSidebar,
} from "@/components/ui/sidebar";

const route = useRoute();
const auth = useAuthStore();
const user = computed(() => ({
  name: auth.userName || "User",
  email: hostSessionMode ? "Host session" : auth.userEmail || "user@example.com",
  avatar: "",
}));
const { $can } = useNuxtApp();

const navMain = computed(() => buildAdminNavigation($can));
const brandTarget = computed(() => hostSessionMode ? hostEntryRoute(auth.permissions) : $can(Permissions.Home.View) ? "/home" : "/account");
const { setOpenMobile } = useSidebar();
watch(() => route.path, () => setOpenMobile(false));

const props = defineProps<{
  side?: "left" | "right";
  variant?: "sidebar" | "floating" | "inset";
  collapsible?: "offcanvas" | "icon" | "none";
  class?: any;
}>();

</script>

<template>
  <Sidebar v-bind="props">
    <SidebarHeader>
      <SidebarMenu>
        <SidebarMenuItem>
          <SidebarMenuButton size="lg" as-child>
            <NuxtLink :to="brandTarget" @click="setOpenMobile(false)">
              <div
                class="flex aspect-square size-8 items-center justify-center rounded-lg bg-sidebar-primary text-sidebar-primary-foreground"
              >
                <Command class="size-4" />
              </div>
              <div class="grid flex-1 text-left text-sm leading-tight">
                <span class="truncate font-medium">hs-sql-agent</span>
                <span class="truncate text-xs">Admin Console</span>
              </div>
            </NuxtLink>
          </SidebarMenuButton>
        </SidebarMenuItem>
      </SidebarMenu>
    </SidebarHeader>
    <SidebarContent>
      <nav aria-label="Administration">
      <SidebarGroup v-for="item in navMain" :key="item.title">
        <SidebarGroupLabel>{{ item.title }}</SidebarGroupLabel>
        <SidebarGroupContent>
          <SidebarMenu>
            <SidebarMenuItem
              v-for="childItem in item.items"
              :key="childItem.url"
            >
              <SidebarMenuButton
                as-child
                :is-active="isAdminNavigationActive(route.path, childItem.url)"
              >
                <NuxtLink :to="childItem.url" @click="setOpenMobile(false)">
                  <span>{{ childItem.title }}</span>
                </NuxtLink>
              </SidebarMenuButton>
            </SidebarMenuItem>
          </SidebarMenu>
        </SidebarGroupContent>
      </SidebarGroup>
      </nav>
    </SidebarContent>
    <SidebarFooter>
      <NavUser :user="user" />
    </SidebarFooter>
  </Sidebar>
</template>
