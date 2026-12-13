import { describe, expect, it } from "vitest"
import { xiorInstanceSession } from "./xiorInstance"
import { authSessionRevision, advanceAuthRequestEpoch } from "@/lib/auth-session"

describe("session-scoped HTTP responses", () => {
  it.each([200, 401, 403])("rejects stale HTTP %i without invalidating the current identity", async status => {
    let resolve!: (response: Response) => void
    let started!: () => void
    const dispatched = new Promise<void>(done => { started = done })
    const revision = authSessionRevision.value
    const pending = xiorInstanceSession.get("/probe", {
      fetch: () => new Promise<Response>(done => { resolve = done; started() }),
    })
    const result = expect(pending).rejects.toThrow("Session changed while request was in flight")
    await dispatched
    advanceAuthRequestEpoch()
    resolve(new Response("{}", { status, headers: { "Content-Type": "application/json" } }))
    await result
    expect(authSessionRevision.value).toBe(revision)
  })
})
