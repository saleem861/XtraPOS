import type { CurrentUser, DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

/** الملاحظة 21: خادم المركز الذي يتصل به الموبايل «الجهاز التابع» مباشرة. */
export interface CentralHostStatus {
  mode: "CentralHost";
  configured: boolean;
  publicOrigin: string | null;
  databaseName: string | null;
  setupTokenPending: boolean;
  /** الموقع العام: الموبايل الجديد يُربط برمز شركته (مركز كل شركة من ترخيصها). */
  companyJoin?: boolean;
}

export interface CentralHostSetupInput {
  setupToken?: string;
  adminUsername?: string;
  adminPassword?: string;
  server: string;
  port: number | null;
  databaseName: string;
  username: string;
  password: string;
  publicOrigin: string;
}

export interface PairingBranch {
  branchId: string;
  branchName: string;
  businessName: string;
}

export interface Pairing {
  pairingToken: string;
  nextPosNumber: number;
  branches: PairingBranch[];
  /** رمز الشركة الذي بدأ به الربط (يُرسل مع تسجيل الجهاز ليصل لمركز نفس الشركة). */
  joinCode?: string;
}

/** رأس رمز الشركة: يحدد مركز الشركة قبل أن يُربط الجهاز. */
export const COMPANY_JOIN_HEADER = "X-Company-Join";

/** رمز الشركة من رابط QR (‎/?join=XJ-…‎)، إن وُجد. */
export function joinCodeFromUrl(search: string = window.location.search): string {
  try {
    return (new URLSearchParams(search).get("join") ?? "").trim().toUpperCase().slice(0, 20);
  } catch {
    return "";
  }
}

/** موبايل جديد: رمز الشركة ← اسمها. */
export function findCompany(joinCode: string): Promise<{ companyName: string }> {
  return send(
    "/api/central-host/company",
    { method: "POST", headers: json, body: JSON.stringify({ joinCode }) },
    "تعذر التحقق من رمز الشركة.",
  );
}

const DEVICE_KEY = "xtrapos.centralHost.device";

async function message(response: Response, fallback: string): Promise<string> {
  try {
    const body = (await response.json()) as { message?: string };
    return body.message?.trim() || fallback;
  } catch {
    return fallback;
  }
}

async function send<T>(url: string, init: RequestInit, fallback: string): Promise<T> {
  let response: Response;
  try {
    response = await fetch(url, init);
  } catch {
    throw new SetupClientError("تعذر الاتصال بخادم المركز. تأكد من الإنترنت ثم أعد المحاولة.");
  }
  if (!response.ok) throw new SetupClientError(await message(response, fallback));
  if (response.status === 204) return undefined as T;
  return (await response.json()) as T;
}

const json = { "Content-Type": "application/json", Accept: "application/json" };

export function getCentralHostStatus(): Promise<CentralHostStatus> {
  return send("/api/central-host/status", { headers: { Accept: "application/json" } }, "تعذر قراءة حالة خادم المركز.");
}

export function saveCentralHostSetup(input: CentralHostSetupInput): Promise<{ configured: boolean; publicOrigin: string }> {
  return send("/api/central-host/setup", { method: "POST", headers: json, body: JSON.stringify(input) }, "تعذر حفظ إعداد المركز.");
}

function joinHeaders(joinCode?: string): Record<string, string> {
  return joinCode ? { ...json, [COMPANY_JOIN_HEADER]: joinCode } : json;
}

export async function startPairing(username: string, password: string, joinCode?: string): Promise<Pairing> {
  const pairing = await send<Pairing>(
    "/api/central-host/pairing",
    { method: "POST", headers: joinHeaders(joinCode), body: JSON.stringify({ username, password }) },
    "تعذر دخول المدير.",
  );
  return joinCode ? { ...pairing, joinCode } : pairing;
}

export function registerFollower(pairingToken: string, branchId: string, deviceName: string, platform: string, joinCode?: string): Promise<DeviceSession> {
  return send(
    "/api/central-host/devices",
    { method: "POST", headers: joinHeaders(joinCode), body: JSON.stringify({ pairingToken, branchId, deviceName, platform }) },
    "تعذر ربط هذا الجهاز.",
  );
}

/** null: الجهاز غير مربوط أو أُلغي ربطه. */
export async function currentFollower(session: DeviceSession): Promise<DeviceSession | null> {
  let response: Response;
  try {
    response = await fetch("/api/central-host/devices/current", { headers: { ...deviceHeaders(session), Accept: "application/json" } });
  } catch {
    throw new SetupClientError("تعذر الاتصال بخادم المركز. تأكد من الإنترنت ثم أعد المحاولة.");
  }
  if (response.status === 401) return null;
  if (!response.ok) throw new SetupClientError(await message(response, "تعذر التحقق من هذا الجهاز."));
  return (await response.json()) as DeviceSession;
}

export async function followerLogin(session: DeviceSession, username: string, password: string): Promise<CurrentUser> {
  const body = await send<{ user: CurrentUser }>(
    "/api/central-host/auth/login",
    { method: "POST", headers: { ...json, ...deviceHeaders(session) }, body: JSON.stringify({ username, password }) },
    "تعذر تسجيل الدخول.",
  );
  return body.user;
}

export async function followerMe(session: DeviceSession): Promise<CurrentUser | null> {
  const response = await fetch("/api/central-host/auth/me", { headers: { ...deviceHeaders(session), Accept: "application/json" } });
  if (!response.ok) return null;
  return (await response.json()) as CurrentUser;
}

export async function followerLogout(session: DeviceSession): Promise<void> {
  await fetch("/api/central-host/auth/logout", { method: "POST", headers: deviceHeaders(session) }).catch(() => undefined);
}

export function readFollowerDevice(): DeviceSession | null {
  try {
    const raw = localStorage.getItem(DEVICE_KEY);
    if (!raw) return null;
    const value = JSON.parse(raw) as DeviceSession;
    return value?.deviceId && value?.deviceToken ? value : null;
  } catch {
    return null;
  }
}

export function saveFollowerDevice(session: DeviceSession): void {
  try {
    localStorage.setItem(DEVICE_KEY, JSON.stringify(session));
  } catch {
    // التخزين غير متاح: يبقى الربط لهذه الجلسة فقط.
  }
}

export function clearFollowerDevice(): void {
  try {
    localStorage.removeItem(DEVICE_KEY);
  } catch {
    // لا شيء.
  }
}
