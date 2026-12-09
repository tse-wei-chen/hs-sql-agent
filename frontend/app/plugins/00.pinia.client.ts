import { createPinia } from "pinia"
import { useAuthStore } from "@/stores/auth"

// Nuxt 4 uses client rendering in this Admin UI. Install Pinia before the
// permission plugin and route middleware. Construct the store to purge legacy
// credentials; route middleware owns asynchronous server session restoration.
export default defineNuxtPlugin({
  name: "auth-pinia",
  enforce: "pre",
  setup(nuxtApp) {
    const pinia = createPinia()
    nuxtApp.vueApp.use(pinia)
    useAuthStore(pinia)
  },
})
