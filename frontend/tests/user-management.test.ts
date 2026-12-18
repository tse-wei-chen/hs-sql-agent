import { flushPromises, mount } from "@vue/test-utils"
import { createPinia, setActivePinia } from "pinia"
import { expect, it, vi } from "vitest"
import { useAuthStore } from "@/stores/auth"
import Users from "@/pages/auth/user/index.vue"

vi.mock("~/api/member", () => ({
  listMembers: async () => ({
    items: [1, 2].map(id => ({ id, username: "User " + id, isActive: true, roleIds: [] })),
    totalCount: 2,
  }),
}))
vi.mock("~/api/role", () => ({ listRoles: async () => [] }))

it("shows permitted actions without hovering and keeps self-service separate", async () => {
  vi.stubGlobal("definePageMeta", vi.fn())
  const pinia = createPinia()
  setActivePinia(pinia)
  const auth = useAuthStore()
  auth.userId = 1
  const wrapper = mount(Users, {
    global: {
      plugins: [pinia],
      directives: { permission: () => {} },
      stubs: { NuxtLink: { template: "<a><slot /></a>" }, FormField: true, Input: true },
    },
  })
  try {
    await flushPromises()
    expect(wrapper.get('a[to="/account"]').text()).toBe("My account")
    expect(wrapper.text()).toContain("View only")
    expect(wrapper.find('[title="Edit user"]').exists()).toBe(false)
    auth.permissions = [{ permissionId: 1, path: "/auth/user", name: "Users",
      actions: [{ actionId: 2, code: "edit" }] }]
    await flushPromises()
    const edit = wrapper.findAll('[title="Edit user"]')
    expect(edit).toHaveLength(1)
    expect(edit[0]!.isVisible()).toBe(true)
    expect(edit[0]!.element.closest(".opacity-0")).toBeNull()
    expect(wrapper.find('[title="Delete user"]').exists()).toBe(false)
    auth.permissions[0]!.actions = [{ actionId: 3, code: "delete" }]
    await flushPromises()
    expect(wrapper.find('[title="Edit user"]').exists()).toBe(false)
    expect(wrapper.findAll('[title="Delete user"]')).toHaveLength(1)
  } finally {
    wrapper.unmount()
    auth.$dispose()
    vi.unstubAllGlobals()
  }
})
