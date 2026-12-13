import { xiorInstanceSession } from "./xiorInstance";

export interface McpKeyDelegation {
  tools: string[];
  tables: string[];
  permitLimit: number;
  windowSeconds: number;
}

export interface ManagementApiKey {
  id: number;
  name: string;
  keyPrefix: string;
  permissions: string[];
  globalAccess: boolean;
  databaseIds: number[];
  requiresReissue: boolean;
  mcpDelegation?: McpKeyDelegation | null;
  createdAt: string;
  expiresAt: string;
  lastUsedAt: string | null;
  revokedAt: string | null;
  createdBy: string | null;
}

export interface IssuedManagementApiKey {
  key: ManagementApiKey;
  plaintextKey: string;
}

export const listManagementApiKeys = async () =>
  (await xiorInstanceSession.get<ManagementApiKey[]>("/runtime/management-api-keys")).data;

export const listManagementKeyPermissions = async () =>
  (await xiorInstanceSession.get<string[]>("/runtime/management-api-keys/permissions")).data;

export const issueManagementApiKey = async (payload: {
  name: string; expiresAt: string; permissions: string[];
  globalAccess: boolean; databaseIds?: number[]; mcpDelegation?: McpKeyDelegation;
}) => (await xiorInstanceSession.post<IssuedManagementApiKey>("/runtime/management-api-keys", payload)).data;

export const rotateManagementApiKey = async (id: number) =>
  (await xiorInstanceSession.post<IssuedManagementApiKey>(`/runtime/management-api-keys/${id}/rotate`)).data;

export const revokeManagementApiKey = async (id: number) =>
  xiorInstanceSession.post(`/runtime/management-api-keys/${id}/revoke`);
