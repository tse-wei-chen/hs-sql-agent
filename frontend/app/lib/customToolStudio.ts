export interface StudioParameter {
  name: string;
  type: string;
  description: string;
}

// Textual suggestions only. SQL quoting, comments and dialect semantics remain server-validated.
export function inspectTemplateParameters(sql: string, parameters: readonly StudioParameter[]) {
  const placeholders = new Map<string, string>();
  for (const match of sql.matchAll(/\{\{\s*([A-Za-z_][A-Za-z0-9_]*)\s*\}\}/g)) {
    const name = match[1]!;
    if (!placeholders.has(name.toLowerCase())) placeholders.set(name.toLowerCase(), name);
  }
  const declared = new Set<string>();
  const invalid: string[] = [];
  const duplicates: string[] = [];
  const unused: string[] = [];
  for (const parameter of parameters) {
    const name = parameter.name.trim();
    const key = name.toLowerCase();
    if (!/^[A-Za-z_][A-Za-z0-9_]*$/.test(name) || !["string", "number", "boolean"].includes(parameter.type)) invalid.push(name || "(empty)");
    if (declared.has(key)) duplicates.push(name);
    declared.add(key);
    if (!placeholders.has(key)) unused.push(name);
  }
  return { missing: [...placeholders].filter(([key]) => !declared.has(key)).map(([, name]) => name), unused, invalid, duplicates };
}

export function buildTestArguments(
  parameters: readonly StudioParameter[],
  inputs: Readonly<Record<string, string | null>>,
): Record<string, string | boolean | null> {
  return Object.fromEntries(parameters.map(parameter => {
    const name = parameter.name.trim();
    if (!Object.hasOwn(inputs, parameter.name)) throw new Error(`Enter a value for '${name}' or explicitly select NULL.`);
    const value = inputs[parameter.name];
    if (value === null) return [name, null];
    if (typeof value !== "string") throw new Error(`Enter a value for '${name}'.`);
    if (parameter.type === "number") {
      const text = value.trim();
      if (!/^[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?$/.test(text)) throw new Error(`Parameter '${name}' must be a number.`);
      // Keep decimal text intact; the server validates its exact numeric range.
      return [name, text];
    }
    if (parameter.type === "boolean") {
      if (value !== "true" && value !== "false") throw new Error(`Parameter '${name}' must be true or false.`);
      return [name, value === "true"];
    }
    if (parameter.type !== "string") throw new Error(`Unsupported type for '${name}'.`);
    return [name, value];
  }));
}

interface DraftFields {
  name: string;
  description: string;
  type: string;
  sqlTemplate: string;
  dbManagementId?: number | null;
}

export function draftMatchesSaved(
  draft: DraftFields,
  saved: DraftFields & { parametersJson?: string | null },
  parameters: readonly StudioParameter[],
): boolean {
  if (draft.name !== saved.name || draft.description !== saved.description || draft.type !== saved.type ||
      draft.sqlTemplate !== saved.sqlTemplate || draft.dbManagementId !== saved.dbManagementId) return false;
  try {
    const stored = JSON.parse(saved.parametersJson || "[]");
    if (!Array.isArray(stored)) return false;
    const canonical = (items: StudioParameter[]) => JSON.stringify(items.map(p => [p.name, p.type, p.description ?? ""]));
    return canonical([...parameters]) === canonical(stored);
  } catch {
    return false;
  }
}

export function parseQueryResult(data?: string) {
  try {
    const parsed: unknown = JSON.parse(data ?? "");
    if (!Array.isArray(parsed) || !parsed.every(row => row !== null && typeof row === "object" && !Array.isArray(row))) return null;
    const rows = parsed.slice(0, 100) as Record<string, unknown>[];
    const columns = [...new Set(rows.flatMap(row => Object.keys(row)))];
    return { columns, rows, total: parsed.length };
  } catch {
    return null;
  }
}
