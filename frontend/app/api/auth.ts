import { xiorInstance, xiorInstanceToken } from "./xiorInstance";

export const checkFirstRun = async () => {
  const response = await xiorInstance.get("/auth/first-run");
  return response.data;
};

export const signIn = async (email: string, password: string, rememberMe = false) =>
  (await xiorInstance.post("/auth/browser/sign-in?rememberMe=" + rememberMe, { email, password })).data;

export const signUp = async (email: string, password: string) =>
  (await xiorInstance.post("/auth/browser/sign-up", { email, password })).data;

export const getBrowserSession = async () =>
  (await xiorInstance.get("/auth/browser/session")).data;

export const signOut = async () => {
  try { await xiorInstance.post("/auth/browser/sign-out"); }
  catch (error: any) {
    // An already-invalid session is signed out. Network/server errors are not.
    if (error.response?.status !== 401) throw error;
  }
};

export interface AuthSession {
  id: string;
  isCurrent: boolean;
  createdAt: string;
  lastUsedAt: string;
  expiresAt: string;
  ipAddress?: string | null;
  userAgent?: string | null;
}

export const listSessions = async () => {
  const response = await xiorInstanceToken.get<AuthSession[]>("/auth/sessions");
  return response.data;
};

export const revokeSession = async (sessionId: string) => {
  await xiorInstanceToken.delete(`/auth/sessions/${sessionId}`);
};

export const revokeOtherSessions = async () => {
  await xiorInstanceToken.delete("/auth/sessions");
};

export interface AccountProfile {
  id: number;
  username: string;
  mail: string;
  requirePasswordChangeAtNextSignIn: boolean;
  createdAt: string;
  lastLoginAt?: string | null;
}

export const getAccount = async () => {
  const response = await xiorInstanceToken.get<AccountProfile>("/auth/account");
  return response.data;
};

export const updateAccount = async (username: string, email: string) => {
  const response = await xiorInstanceToken.put<AccountProfile>("/auth/account", { username, email });
  return response.data;
};

export const changePassword = async (currentPassword: string, newPassword: string) => {
  await xiorInstanceToken.put("/auth/account/password", { currentPassword, newPassword });
};

export const forgotPassword = async (email: string) => {
  const response = await xiorInstance.post("/auth/forgot-password", { email });
  return response.data;
};

export const resetPassword = async (token: string, newPassword: string) => {
  await xiorInstance.post("/auth/reset-password", { token, newPassword });
};

export const getOidcStatus = async () => {
  const response = await xiorInstance.get<{ enabled: boolean }>("/auth/oidc/status");
  return response.data;
};

export const exchangeOidcCode = async (code: string, rememberMe = false) =>
  (await xiorInstance.post("/auth/browser/oidc/exchange?rememberMe=" + rememberMe, { code })).data;

export const verifyMfa = async (code: string) =>
  (await xiorInstance.post("/auth/browser/mfa/verify", { code })).data;

export interface MfaStatus { enabled: boolean; recoveryCodesRemaining: number }
export interface MfaSetup { secret: string; otpAuthUri: string }
export const getMfaStatus = async () => (await xiorInstanceToken.get<MfaStatus>("/auth/mfa/status")).data;
export const beginMfaSetup = async () => (await xiorInstanceToken.post<MfaSetup>("/auth/mfa/setup")).data;
export const confirmMfaSetup = async (code: string) => (await xiorInstanceToken.post<{ recoveryCodes: string[] }>("/auth/mfa/confirm", { code })).data;
export const disableMfa = async (code: string) => { await xiorInstanceToken.post("/auth/mfa/disable", { code }); };
