import { describe, expect, it } from "vitest";
import { inspectTemplateParameters, buildTestArguments, draftMatchesSaved, parseQueryResult } from "./customToolStudio";

const parameter = (name: string, type = "string") => ({ name, type, description: "" });

describe("custom tool studio", () => {
  it("suggests missing placeholders once, ignoring case, and identifies unused declarations", () => {
    expect(inspectTemplateParameters("SELECT {{ id }}, {{ID}}, {{status}}", [parameter("Id"), parameter("extra")])).toEqual({
      missing: ["status"], unused: ["extra"], invalid: [], duplicates: [],
    });
  });

  it("detects invalid names, unsupported types and duplicate declarations", () => {
    const result = inspectTemplateParameters("SELECT {{id}}", [parameter("id"), parameter("ID"), parameter("9x"), parameter("other", "integer")]);
    expect(result.duplicates).toEqual(["ID"]);
    expect(result.invalid).toEqual(["9x", "other"]);
  });

  it("keeps exact decimal text and distinguishes explicit null, empty string and missing values", () => {
    const parameters = [parameter("n", "number"), parameter("s"), parameter("b", "boolean"), parameter("z")];
    expect(buildTestArguments(parameters, { n: "12345678901234567890.123", s: "", b: "false", z: null })).toEqual({ n: "12345678901234567890.123", s: "", b: false, z: null });
    expect(() => buildTestArguments(parameters, { n: "1", b: "true", z: null })).toThrow("s");
    expect(() => buildTestArguments([parameter("n", "number")], { n: "1 OR 1=1" })).toThrow("n");
    expect(() => buildTestArguments([parameter("b", "boolean")], { b: "yes" })).toThrow("b");
    expect(buildTestArguments([parameter(" id ", "number")], { " id ": "42" })).toEqual({ id: "42" });
  });

  it("requires matching persisted SQL, database, operation and parameter contract before testing", () => {
    const saved = { id: 7, name: "orders", description: "Orders", type: "Query", sqlTemplate: "SELECT {{id}}", dbManagementId: 42, parametersJson: JSON.stringify([parameter("id", "number")]) };
    expect(draftMatchesSaved(saved, saved, [parameter("id", "number")])).toBe(true);
    expect(draftMatchesSaved({ ...saved, dbManagementId: 9 }, saved, [parameter("id", "number")])).toBe(false);
    expect(draftMatchesSaved({ ...saved, sqlTemplate: "SELECT 2" }, saved, [parameter("id", "number")])).toBe(false);
    expect(draftMatchesSaved(saved, saved, [parameter("id")])).toBe(false);
  });

  it("renders only bounded row-object results as a table and preserves arbitrary JSON separately", () => {
    expect(parseQueryResult('[{"id":1},{"name":"A","id":2}]')).toEqual({ columns: ["id", "name"], rows: [{ id: 1 }, { name: "A", id: 2 }], total: 2 });
    expect(parseQueryResult('{"committed":false}')).toBeNull();
    expect(parseQueryResult('[1,2]')).toBeNull();
    expect(parseQueryResult(JSON.stringify(Array.from({ length: 101 }, (_, id) => ({ id }))))?.rows).toHaveLength(100);
  });
});
