import type { TestDbConnectionRequest } from "@/api/runtime";

export interface DbConnectionFormValues {
  sqlProvider: string;
  host: string;
  port: string;
  username: string;
  password: string;
  database: string;
  TrustServerCertificate: boolean;
  Encrypt: boolean;
  SslMode: "VerifyFull" | "DriverDefault";
}

export const readDbTransportSettings = (extraSettings?: string | null, existing = extraSettings !== undefined): Pick<DbConnectionFormValues, "TrustServerCertificate" | "Encrypt" | "SslMode"> => {
  const settings = extraSettings ? JSON.parse(extraSettings) : {};
  return {
    TrustServerCertificate: settings.TrustServerCertificate ?? false,
    Encrypt: settings.Encrypt ?? true,
    SslMode: settings.SslMode === "VerifyFull" ? "VerifyFull" : settings.SslMode === "DriverDefault" || existing ? "DriverDefault" : "VerifyFull",
  };
};

export const supportsVerifiedTls = (provider: string): boolean =>
  provider.toLowerCase() === "postgres" || provider.toLowerCase() === "mysql";

export const serializeDbTransportSettings = (values: DbConnectionFormValues): string =>
  JSON.stringify(supportsVerifiedTls(values.sqlProvider)
    ? { SslMode: values.SslMode }
    : { TrustServerCertificate: values.TrustServerCertificate, Encrypt: values.Encrypt });

export const requiresDbPassword = (sqlProvider: string): boolean =>
  sqlProvider !== "Sqlite";

export const connectionIdentityChanged = (
  current: DbConnectionFormValues,
  saved: DbConnectionFormValues,
): boolean =>
  current.sqlProvider !== saved.sqlProvider ||
  current.host !== saved.host ||
  current.port !== saved.port ||
  current.username !== saved.username ||
  current.database !== saved.database ||
  current.TrustServerCertificate !== saved.TrustServerCertificate ||
  current.Encrypt !== saved.Encrypt ||
  current.SslMode !== saved.SslMode;

export const buildDbConnectionTestRequest = (
  values: DbConnectionFormValues,
  editingId: number | null,
): TestDbConnectionRequest => {
  if (editingId && !values.password.trim()) {
    return {
      dbSettingMode: 0,
      dbManagementId: editingId,
    };
  }

  return {
    dbSettingMode: 1,
    dbManagementId: undefined,
    sqlProvider: values.sqlProvider,
    host: values.host,
    port: values.port,
    username: values.username,
    password: values.password,
    database: values.database,
    extraSettings: serializeDbTransportSettings(values),
  };
};
