import { beforeEach, describe, expect, it } from "vitest"
import { clearLegacyAuthStorage } from "./auth-session"

describe("legacy authentication cleanup", () => {
  beforeEach(() => { localStorage.clear(); sessionStorage.clear() })

  it("removes all legacy authentication artifacts from both web stores", () => {
    for (const storage of [localStorage, sessionStorage]) {
      for (const key of ["accessToken", "refreshToken", "permissions", "userEmail", "userName", "mfaToken"])
        storage.setItem(key, "legacy")
      storage.setItem("theme", "dark")
    }
    clearLegacyAuthStorage()
    for (const storage of [localStorage, sessionStorage]) {
      expect(storage.length).toBe(1)
      expect(storage.getItem("theme")).toBe("dark")
    }
  })

  it("leaves another application's mounted authentication namespace untouched", () => {
    localStorage.setItem("hs-sql-agent:/other/:accessToken", "other")
    clearLegacyAuthStorage()
    expect(localStorage.getItem("hs-sql-agent:/other/:accessToken")).toBe("other")
  })
})
