// The server emits this marker before any module is loaded. Never derive an
// API or credential destination from the current route or an arbitrary URL.
function documentBase(): string {
  return typeof document === "undefined"
    ? "/"
    : document.querySelector<HTMLMetaElement>('meta[name="hs-sql-agent-base"]')?.content ?? "/";
}

export function mountedPath(path: string, base = documentBase()): string {
  if (!/^\/(?:[A-Za-z0-9][A-Za-z0-9_-]*\/)*$/.test(base)) {
    throw new Error("Invalid HsSqlAgent mount base.");
  }
  if (!path.startsWith("/") || path.startsWith("//") || path.includes("\\")) {
    throw new Error("Expected an application-relative path.");
  }
  return base.slice(0, -1) + path;
}

export function mountStorageKey(key: string, base = documentBase()): string {
  const prefix = mountedPath("/", base);
  return prefix === "/" ? key : `hs-sql-agent:${prefix}:${key}`;
}
