<script setup lang="ts">
import { computed, onMounted, ref } from "vue";
import { Button } from "@/components/ui/button";
import {
  Card,
  CardContent,
  CardDescription,
  CardHeader,
  CardTitle,
} from "@/components/ui/card";
import { Badge } from "@/components/ui/badge";
import { Checkbox } from "@/components/ui/checkbox";
import { Field, FieldGroup, FieldLabel } from "@/components/ui/field";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Edit2, LogOut, Power, PowerOff, Save, Trash2, UserPlus, X } from "@lucide/vue";
import FormField from "@/components/FormField.vue";
import PasswordInput from "@/components/PasswordInput.vue";
import {
  createMember,
  deleteMember,
  listMembers,
  updateMemberRoles,
  updateMemberStatus,
  revokeMemberSessions,
  requireMemberPasswordChange,
  type Member,
} from "~/api/member";
import {
  listRoles,
  type Role,
} from "~/api/role";
import { toast } from "vue-sonner"
import { useForm } from "vee-validate";
import { useAuthStore } from "@/stores/auth";
import { hasPermissionKey, Permissions } from "@/lib/permissions";

const auth = useAuthStore();
const currentUserId = computed(() => auth.userId);
const canEdit = computed(() => hasPermissionKey(auth.permissions, Permissions.Auth.User.Edit));
const canDelete = computed(() => hasPermissionKey(auth.permissions, Permissions.Auth.User.Delete));

definePageMeta({
  layout: "default",
  permission: "/auth/user.view",
});

interface UserFormValues {
  email: string;
  username: string;
  password: string;
}

const { meta, values, setValues, resetForm: resetVeeForm, handleSubmit } = useForm<UserFormValues>({
  initialValues: {
    email: "",
    username: "",
    password: "",
  },
});

const members = ref<Member[]>([]);
const roles = ref<Role[]>([]);
const selectedRoleIds = ref<number[]>([]);
const assignAllRoles = ref(false);
const loading = ref(false);
const saving = ref(false);
const editingId = ref<number | null>(null);
const loadError = ref("");
const search = ref("");
const statusFilter = ref("");
const roleFilter = ref("");
const page = ref(1);
const totalCount = ref(0);

const roleMap = computed(() => new Map(roles.value.map((role) => [role.id, role])));

const selectedRoleNames = computed(() => {
  return selectedRoleIds.value
    .map((id) => roleMap.value.get(id)?.name)
    .filter(Boolean) as string[];
});

const toggleRole = (roleId: number, checked: boolean | "indeterminate") => {
  if (checked === true) {
    if (!selectedRoleIds.value.includes(roleId)) selectedRoleIds.value.push(roleId);
    return;
  }

  selectedRoleIds.value = selectedRoleIds.value.filter((id) => id !== roleId);
};

const memberRoleNames = (member: Member) => {
  if (member.roles?.length) return member.roles;
  return (member.roleIds ?? [])
    .map((id) => roleMap.value.get(id)?.name)
    .filter(Boolean) as string[];
};

const load = async () => {
  loading.value = true;
  loadError.value = "";
  try {
    const [memberData, roleData] = await Promise.all([listMembers({
      search: search.value || undefined,
      isActive: statusFilter.value === "" ? undefined : statusFilter.value === "active",
      roleId: roleFilter.value || undefined,
      page: page.value,
      pageSize: 20,
    }), listRoles()]);
    members.value = memberData.items;
    totalCount.value = memberData.totalCount;
    roles.value = roleData;
  } catch (error: any) {
    loadError.value = error?.response?.data || "Failed to load users.";
  } finally {
    loading.value = false;
  }
};

const resetForm = () => {
  resetVeeForm();
  selectedRoleIds.value = [];
  assignAllRoles.value = false;
  editingId.value = null;
};

const startEdit = (member: Member) => {
  editingId.value = member.id;
  setValues({
    email: member.mail,
    username: member.username,
    password: "",
  });
  selectedRoleIds.value = [...(member.roleIds ?? [])];
  assignAllRoles.value = false;
  window.scrollTo({ top: 0, behavior: "smooth" });
};

const save = async () => {
  saving.value = true;
  try {
    if (editingId.value) {
      await updateMemberRoles(editingId.value, assignAllRoles.value ? roles.value.map((role) => role.id) : selectedRoleIds.value);
    } else {
      await createMember({
        email: values.email.trim(),
        username: values.username?.trim() || undefined,
        password: values.password,
        assignAllRoles: assignAllRoles.value,
        roleIds: selectedRoleIds.value,
      });
    }

    resetForm();
    await load();
  } catch (error: any) {
    toast.error(error?.response?.data || "Failed to save user.");
  } finally {
    saving.value = false;
  }
};

const onSave = handleSubmit(save);

const remove = async (member: Member) => {
  if (!confirm(`Delete user "${member.mail}"?`)) return;

  try {
    await deleteMember(member.id);
    await load();
  } catch (error: any) {
    toast.error(error?.response?.data || "Failed to delete user.");
  }
};

const toggleStatus = async (member: Member) => {
  const action = member.isActive ? "disable" : "enable";
  if (!confirm(`${action[0].toUpperCase()}${action.slice(1)} user "${member.mail}"?`)) return;

  try {
    await updateMemberStatus(member.id, !member.isActive);
    await load();
    toast.success(`User ${action}d.`);
  } catch (error: any) {
    toast.error(error?.response?.data || `Failed to ${action} user.`);
  }
};

const revokeSessions = async (member: Member) => {
  if (!confirm(`Sign out all sessions for "${member.mail}"?`)) return;
  try {
    await revokeMemberSessions(member.id);
    toast.success("All user sessions were revoked.");
  } catch (error: any) {
    toast.error(error?.response?.data || "Failed to revoke user sessions.");
  }
};

const requirePasswordChange = async (member: Member) => {
  if (!confirm(`Require "${member.mail}" to change password on next sign-in?`)) return;
  try {
    await requireMemberPasswordChange(member.id);
    toast.success("Password change is now required and existing sessions were revoked.");
  } catch (error: any) {
    toast.error(error?.response?.data || "Failed to require password change.");
  }
};

onMounted(load);
</script>

<template>
  <div class="space-y-6">
    <Card>
      <CardHeader class="border-b">
        <CardTitle>{{ editingId ? "Edit User Roles" : "Create User" }}</CardTitle>
        <CardDescription>
          Create a member account and assign one or more roles.
        </CardDescription>
      </CardHeader>
      <CardContent class="pt-6">
        <form class="space-y-6" @submit.prevent="onSave">
          <FieldGroup class="grid gap-4 md:grid-cols-2">
            <FormField name="email" rules="required|email" label="Email">
              <template #default="{ field }">
                <Input v-bind="field" id="email" type="email" placeholder="operator@example.com" :disabled="!!editingId" />
              </template>
            </FormField>

            <FormField name="username" label="Username">
              <template #default="{ field }">
                <Input v-bind="field" id="username" placeholder="operator" :disabled="!!editingId" />
              </template>
            </FormField>

            <FormField v-if="!editingId" name="password" rules="required|min:8" label="Password" class="md:col-span-2" rightAddon>
              <template #default="{ field }">
                <PasswordInput v-bind="field" id="password" placeholder="At least 8 characters" />
              </template>
            </FormField>
          </FieldGroup>

          <Field>
            <div class="mb-3 flex items-center justify-between">
              <FieldLabel>Roles</FieldLabel>
              <span class="text-xs text-muted-foreground">
                {{ assignAllRoles ? "All roles" : `${selectedRoleIds.length} selected` }}
              </span>
            </div>

            <div class="mb-3 flex items-center gap-2 rounded-md border bg-muted/20 p-3">
              <Checkbox
                id="assignAllRoles"
                v-model="assignAllRoles"
              />
              <Label for="assignAllRoles" class="cursor-pointer text-sm">
                Select all current roles
              </Label>
            </div>

            <div v-if="loading" class="rounded-md border p-4 text-sm text-muted-foreground">
              Loading roles...
            </div>
            <div v-else-if="loadError" class="rounded-md border border-destructive/30 bg-destructive/5 p-4 text-sm text-destructive">
              {{ loadError }}
            </div>
            <div v-else-if="roles.length === 0" class="rounded-md border p-4 text-sm text-muted-foreground">
              No roles defined yet.
            </div>
            <div v-else class="grid gap-3 md:grid-cols-2">
              <label
                v-for="role in roles"
                :key="role.id"
                class="flex cursor-pointer items-start gap-3 rounded-md border p-3 transition-colors hover:border-primary/50"
                :class="assignAllRoles || selectedRoleIds.includes(role.id) ? 'bg-primary/5 border-primary/40' : 'bg-card'"
              >
                <Checkbox
                  :disabled="assignAllRoles"
                  v-model="computed({
                    get: () => assignAllRoles || selectedRoleIds.includes(role.id),
                    set: (val) => toggleRole(role.id, val)
                  }).value"
                />
                <span>
                  <span class="block text-sm font-medium">{{ role.name }}</span>
                  <span class="block text-xs text-muted-foreground">{{ role.description || "No description" }}</span>
                </span>
              </label>
            </div>
          </Field>

          <div v-if="selectedRoleNames.length" class="flex flex-wrap gap-1.5">
            <Badge v-for="name in selectedRoleNames" :key="name" variant="outline">
              {{ name }}
            </Badge>
          </div>

          <div class="flex justify-end gap-2 pt-2">
            <Button v-if="editingId" type="button" variant="ghost" @click="resetForm">
              <X class="mr-2 size-4" /> Cancel
            </Button>
            <Button type="submit" :disabled="(!editingId && !meta.valid) || saving" v-permission="[editingId ? 'edit' : 'create']">
              <Save v-if="!saving" class="mr-2 size-4" />
              {{ saving ? "Saving..." : editingId ? "Update Roles" : "Create User" }}
            </Button>
          </div>
        </form>
      </CardContent>
    </Card>

    <Card>
      <CardHeader class="border-b">
        <CardTitle>Registered Users</CardTitle>
      </CardHeader>
      <CardContent class="pt-6">
        <div class="mb-4 grid gap-2 md:grid-cols-4">
          <Input v-model="search" placeholder="Search email or username" />
          <select v-model="statusFilter" class="h-9 rounded-md border bg-background px-3 text-sm">
            <option value="">All statuses</option><option value="active">Active</option><option value="disabled">Disabled</option>
          </select>
          <select v-model="roleFilter" class="h-9 rounded-md border bg-background px-3 text-sm">
            <option value="">All roles</option><option v-for="role in roles" :key="role.id" :value="role.id">{{ role.name }}</option>
          </select>
          <Button @click="page = 1; load()">Search</Button>
        </div>
        <div v-if="loading" class="py-8 text-center text-sm text-muted-foreground">
          Loading users...
        </div>
        <div v-else-if="members.length === 0" class="py-8 text-center text-sm text-muted-foreground">
          No users defined yet.
        </div>
        <div v-else class="grid gap-4 lg:grid-cols-2">
          <div
            v-for="member in members"
            :key="member.id"
            class="flex min-w-0 flex-col rounded-lg border bg-card p-4 shadow-sm transition-colors hover:border-primary/50"
          >
            <div class="mb-3 flex flex-col gap-3">
              <div class="min-w-0">
                <div class="flex items-center gap-2">
                  <UserPlus class="size-4 text-muted-foreground" />
                  <span class="truncate font-bold text-sm">{{ member.username }}</span>
                  <Badge v-if="member.id === currentUserId" class="h-5 min-w-5 rounded-full px-1 font-mono tabular-nums transition-colors bg-green-100 text-green-700 border-green-200">You</Badge>
                  <Badge :variant="member.isActive ? 'outline' : 'destructive'">
                    {{ member.isActive ? "Active" : "Disabled" }}
                  </Badge>
                </div>
                <p class="mt-1 truncate font-mono text-xs text-muted-foreground">
                  {{ member.mail }}
                </p>
                <p class="mt-1 text-xs text-muted-foreground">
                  Created {{ new Date(member.createdAt).toLocaleString() }} · Last login {{ member.lastLoginAt ? new Date(member.lastLoginAt).toLocaleString() : "Never" }} · {{ member.activeSessionCount }} sessions
                </p>
              </div>
              <Button v-if="member.id === currentUserId" as-child variant="outline" size="sm" class="self-start">
                <NuxtLink to="/account">My account</NuxtLink>
              </Button>
              <p v-else-if="!canEdit && !canDelete" class="text-xs text-muted-foreground">View only</p>
              <div v-else class="flex flex-wrap items-center gap-1">
                <Button variant="ghost" size="icon" class="h-8 w-8" title="Sign out all sessions" aria-label="Sign out all sessions" @click="revokeSessions(member)" v-if="canEdit">
                  <LogOut class="size-4" />
                </Button>
                <Button variant="ghost" size="sm" class="h-8" title="Require password change" @click="requirePasswordChange(member)" v-if="canEdit">
                  Require password change
                </Button>
                <Button
                  variant="ghost"
                  size="icon"
                  class="h-8 w-8"
                  :title="member.isActive ? 'Disable user' : 'Enable user'"
                  :aria-label="member.isActive ? 'Disable user' : 'Enable user'"
                  @click="toggleStatus(member)"
                  v-if="canEdit"
                >
                  <PowerOff v-if="member.isActive" class="size-4" />
                  <Power v-else class="size-4" />
                </Button>
                <Button variant="ghost" size="icon" class="h-8 w-8" title="Edit user" aria-label="Edit user" @click="startEdit(member)" v-if="canEdit">
                  <Edit2 class="size-4" />
                </Button>
                <Button variant="ghost" size="icon" class="h-8 w-8 text-destructive" title="Delete user" aria-label="Delete user" @click="remove(member)" v-if="canDelete">
                  <Trash2 class="size-4" />
                </Button>
              </div>
            </div>

            <div class="mt-auto border-t pt-3">
              <div class="mb-2 text-[0.65rem] uppercase tracking-wider text-muted-foreground">
                Roles
              </div>
              <div v-if="memberRoleNames(member).length" class="flex flex-wrap gap-1.5">
                <Badge v-for="name in memberRoleNames(member)" :key="name" variant="outline">
                  {{ name }}
                </Badge>
              </div>
              <div v-else class="text-xs text-muted-foreground">No roles assigned.</div>
            </div>
          </div>
        </div>
        <div class="mt-4 flex items-center justify-end gap-2">
          <Button variant="outline" :disabled="page <= 1" @click="page--; load()">Previous</Button>
          <span class="text-sm text-muted-foreground">Page {{ page }} · Total {{ totalCount }}</span>
          <Button variant="outline" :disabled="page * 20 >= totalCount" @click="page++; load()">Next</Button>
        </div>
      </CardContent>
    </Card>
  </div>
</template>
