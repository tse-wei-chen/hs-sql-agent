import { describe, expect, it } from "vitest";
import {
  buildDbConnectionTestRequest,
  requiresDbPassword,
  readDbTransportSettings,
  connectionIdentityChanged,
  type DbConnectionFormValues,
} from "./db-management";

const values: DbConnectionFormValues = {
  sqlProvider: "Postgres",
  host: "new-host",
  port: "5432",
  username: "user",
  password: "",
  database: "app",
  TrustServerCertificate: false,
  Encrypt: true,
};

describe("readDbTransportSettings", () => {
  it("defaults to encrypted and certificate-validated connections", () => {
    expect(readDbTransportSettings()).toEqual({
      Encrypt: true,
      TrustServerCertificate: false,
    });
  });

  it("preserves explicit legacy SQL Server transport choices", () => {
    expect(readDbTransportSettings('{"Encrypt":false,"TrustServerCertificate":true}')).toEqual({
      Encrypt: false,
      TrustServerCertificate: true,
    });
  });
});

describe("requiresDbPassword", () => {
  it("requires a password for credential-based providers", () => {
    expect(requiresDbPassword("Postgres")).toBe(true);
    expect(requiresDbPassword("MySQL")).toBe(true);
  });

  it("does not require a password where the form has no credential field", () => {
    expect(requiresDbPassword("Sqlite")).toBe(false);
  });
});

describe("buildDbConnectionTestRequest", () => {
  it("tests the saved connection when an edit keeps the password blank", () => {
    expect(buildDbConnectionTestRequest(values, 42)).toEqual({
      dbSettingMode: 0,
      dbManagementId: 42,
    });
  });

  it("tests edited values when a replacement password is supplied", () => {
    const request = buildDbConnectionTestRequest(
      { ...values, password: "replacement" },
      42,
    );

    expect(request).toMatchObject({
      dbSettingMode: 1,
      dbManagementId: undefined,
      host: "new-host",
      password: "replacement",
    });
  });

  it("tests form values for a new connection", () => {
    expect(buildDbConnectionTestRequest(values, null)).toMatchObject({
      dbSettingMode: 1,
      host: "new-host",
      password: "",
    });
  });
});

describe("connectionIdentityChanged", () => {
  it("requires a replacement credential when the saved destination or TLS policy changes", () => {
    const original = { ...values, host: "old-host" };
    expect(connectionIdentityChanged(values, original)).toBe(true);
    expect(connectionIdentityChanged({ ...original, Encrypt: false }, original)).toBe(true);
    expect(connectionIdentityChanged({ ...original, password: "replacement" }, original)).toBe(false);
  });

  it("does not change connection identity when only the password is edited", () => {
    expect(connectionIdentityChanged(values, { ...values, password: "not-part-of-identity" })).toBe(false);
  });
});
