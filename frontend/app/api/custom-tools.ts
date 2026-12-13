import { xiorInstanceSession } from "./xiorInstance";

export interface CustomSqlTool {
  id: number;
  name: string;
  description: string;
  sqlTemplate: string;
  type: "Query" | "DML";
  parametersJson?: string | null;
  dbManagementId?: number | null;
  status: "Draft" | "Published" | "Disabled";
  publishedRevisionId?: number | null;
  createdAt: string;
  lastModifiedAt?: string | null;
}

export const listCustomSqlTools = async (): Promise<CustomSqlTool[]> => {
  const response = await xiorInstanceSession.get("/CustomSqlTool");
  return response.data;
};

export const getCustomSqlTool = async (id: number): Promise<CustomSqlTool> => {
  const response = await xiorInstanceSession.get(`/CustomSqlTool/${id}`);
  return response.data;
};

export const createCustomSqlTool = async (
  payload: Partial<CustomSqlTool>,
): Promise<CustomSqlTool> => {
  const response = await xiorInstanceSession.post("/CustomSqlTool", payload);
  return response.data;
};

export const updateCustomSqlTool = async (
  id: number,
  payload: Partial<CustomSqlTool>,
): Promise<CustomSqlTool> => {
  const response = await xiorInstanceSession.put(`/CustomSqlTool/${id}`, payload);
  return response.data;
};

export const deleteCustomSqlTool = async (id: number): Promise<void> => {
  await xiorInstanceSession.delete(`/CustomSqlTool/${id}`);
};

export interface CustomSqlToolRevision {
  id: number;
  customSqlToolId: number;
  revisionNumber: number;
  dbManagementId: number;
  name: string;
  description: string;
  sqlTemplate: string;
  type: "Query" | "DML";
  parametersJson?: string | null;
  diffJson: string;
  publishedBy?: string | null;
  publishedAt: string;
}

export const listCustomSqlToolRevisions = async (id: number): Promise<CustomSqlToolRevision[]> => {
  const response = await xiorInstanceSession.get(`/CustomSqlTool/${id}/revisions`);
  return response.data;
};

export interface CustomSqlToolImpact {
  toolId: number;
  draftDbManagementId?: number | null;
  draftDatabaseName?: string | null;
  publishedDbManagementId?: number | null;
  publishedDatabaseName?: string | null;
  currentlyExposedToKeys: Array<{ id: number; name: string; keyPrefix: string }>;
  wouldExposeToKeys: Array<{ id: number; name: string; keyPrefix: string }>;
  breakingChanges: string[];
  sqlChanged: boolean;
}

export const getCustomSqlToolImpact = async (id: number): Promise<CustomSqlToolImpact> => {
  const response = await xiorInstanceSession.get(`/CustomSqlTool/${id}/impact`);
  return response.data;
};

export const publishCustomSqlTool = async (id: number): Promise<CustomSqlTool> => {
  const response = await xiorInstanceSession.post(`/CustomSqlTool/${id}/publish`);
  return response.data;
};

export const disableCustomSqlTool = async (id: number): Promise<CustomSqlTool> => {
  const response = await xiorInstanceSession.post(`/CustomSqlTool/${id}/disable`);
  return response.data;
};

export const rollbackCustomSqlTool = async (id: number, revisionId: number): Promise<CustomSqlTool> => {
  const response = await xiorInstanceSession.post(`/CustomSqlTool/${id}/rollback/${revisionId}`);
  return response.data;
};

export interface TestExecuteRequest {
  toolId: number;
  parameters?: Record<string, string | number | boolean | null>;
}

export interface TestExecuteResult {
  success: boolean;
  data?: string;
  error?: string;
}

export const testExecuteCustomSqlTool = async (
  payload: TestExecuteRequest,
): Promise<TestExecuteResult> => {
  const response = await xiorInstanceSession.post(
    "/CustomSqlTool/test-execute",
    payload,
  );
  return response.data;
};

export interface PortableCustomToolDefinition {
  format: "hs-sql-agent.custom-tool";
  schemaVersion: 1;
  name: string;
  description: string;
  type: "Query" | "DML";
  sqlTemplate: string;
  parameters: Array<{ name: string; type: "string" | "number" | "boolean"; description?: string | null }>;
}

export const exportCustomSqlTool = async (
  id: number,
  revisionId?: number,
): Promise<PortableCustomToolDefinition> => {
  const suffix = revisionId === undefined ? "" : `?revisionId=${revisionId}`;
  const response = await xiorInstanceSession.get(`/CustomSqlTool/${id}/export${suffix}`);
  return response.data;
};

export const importCustomSqlTool = async (
  dbManagementId: number,
  definition: Record<string, unknown>,
): Promise<CustomSqlTool> => {
  const response = await xiorInstanceSession.post("/CustomSqlTool/import", { dbManagementId, definition });
  return response.data;
};

export interface CustomToolTemplateDefinition {
  title: string;
  requiredSchema: string;
  definition: PortableCustomToolDefinition;
}

export const listCustomToolTemplates = async (): Promise<CustomToolTemplateDefinition[]> => {
  const response = await xiorInstanceSession.get("/CustomSqlTool/templates");
  return response.data;
};
