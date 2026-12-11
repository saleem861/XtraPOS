import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

/** «ترخيص VellPOS» على حاسوب الشركة (المسار 2). */
export interface CompanyLicense {
  companyId: string;
  companyName: string;
  kind: "Central" | "Standalone" | "";
  status: "Unused" | "Active" | "Suspended" | "Expired" | "";
  maxBranches: number;
  maxDevices: number;
  usedBranches: number;
  usedDevices: number;
  expiresAt: string | null;
  activatedAt: string | null;
  joinCode: string | null;
}

export interface LocalLicense {
  activated: boolean;
  offline: boolean;
  siteOrigin: string;
  company: CompanyLicense | null;
  message: string | null;
}

export interface LicensePreview {
  companyName: string;
  kind: "Central" | "Standalone";
  status: "Unused" | "Active" | "Suspended" | "Expired";
  maxBranches: number;
  maxDevices: number;
  expiresAt: string | null;
  centralDatabase: string | null;
  activated: boolean;
}

async function send<T>(session: DeviceSession, url: string, init: RequestInit, fallback: string): Promise<T> {
  let response: Response;
  try {
    response = await fetch(url, {
      ...init,
      headers: { ...deviceHeaders(session), Accept: "application/json", ...(init.body ? { "Content-Type": "application/json" } : {}) },
    });
  } catch {
    throw new SetupClientError("تعذر الاتصال بخدمة VellPOS على هذا الحاسوب.");
  }
  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      message = body.message?.trim() || fallback;
    } catch {
      message = response.status === 404 ? "الترخيص غير متاح في هذه النسخة. حدّث التطبيق." : fallback;
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as T;
}

export const getLocalLicense = (session: DeviceSession) =>
  send<LocalLicense>(session, "/api/license/local", { method: "GET" }, "تعذر قراءة حالة الترخيص.");

export const previewLicense = (session: DeviceSession, code: string) =>
  send<LicensePreview>(session, "/api/license/local/check", { method: "POST", body: JSON.stringify({ code }) }, "تعذر التحقق من الرمز.");

export const activateLicense = (session: DeviceSession, code: string) =>
  send<LocalLicense>(session, "/api/license/local/activate", { method: "POST", body: JSON.stringify({ code }) }, "تعذر تفعيل الترخيص.");

export const renewJoinCode = (session: DeviceSession) =>
  send<LocalLicense>(session, "/api/license/local/renew-join-code", { method: "POST" }, "تعذر تجديد رمز الشركة.");

/** شركة جديدة على الموقع: معاينة الرمز من معالج الإعداد (قبل وجود جهاز أو جلسة). */
export async function checkSiteLicense(code: string): Promise<LicensePreview> {
  let response: Response;
  try {
    response = await fetch("/api/license/check", {
      method: "POST",
      headers: { Accept: "application/json", "Content-Type": "application/json" },
      body: JSON.stringify({ code }),
    });
  } catch {
    throw new SetupClientError("تعذر الاتصال بالموقع.");
  }
  if (!response.ok) {
    let message = "تعذر التحقق من الرمز.";
    try {
      const body = (await response.json()) as { message?: string };
      message = body.message?.trim() || message;
    } catch {
      // الرسالة الافتراضية
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as LicensePreview;
}

/** هل يصلح الرمز لتسجيل شركة جديدة؟ رسالة الرفض، أو null. */
export function newCompanyLicenseProblem(preview: LicensePreview): string | null {
  if (preview.activated) return "هذا الرمز مستعمل من قبل. لكل ترخيص رمز واحد يُستعمل مرة واحدة.";
  if (preview.status === "Suspended") return "هذا الترخيص موقوف. تواصل مع مزوّد الخدمة.";
  if (preview.status === "Expired") return "انتهت مدة هذا الترخيص. تواصل مع مزوّد الخدمة.";
  return null;
}

/** ما يُسمح بكتابته في خانة الرمز. */
export const cleanLicenseInput = (value: string) => value.toUpperCase().replace(/[^A-Z0-9\- ]/g, "").slice(0, 20);

/** يقبل الرمز بأي حالة أحرف ومع مسافات أو بدون شرطات: XL-XXXX-XXXX-XX، أو null إن لم يكتمل. */
export function normalizeLicenseCode(value: string): string | null {
  let compact = value.toUpperCase().replace(/[^A-Z0-9]/g, "");
  if (compact.startsWith("XL")) compact = compact.slice(2);
  if (!/^[A-HJKMNP-Z2-9]{10}$/.test(compact)) return null;
  return `XL-${compact.slice(0, 4)}-${compact.slice(4, 8)}-${compact.slice(8)}`;
}

export function joinLink(siteOrigin: string, joinCode: string): string {
  return `${siteOrigin.replace(/\/+$/, "")}/?join=${encodeURIComponent(joinCode)}`;
}

/** بوابة الترخيص على هذا الحاسوب: بلا ترخيص سليم يتوقف البيع والجرد والتقارير. */
export interface LicenseGate {
  state: string;
  blocked: boolean;
  message: string | null;
  companyName: string | null;
  expiresAt: string | null;
  legacy: boolean;
}

/** null حين لا توجد بوابة (الموقع أو نسخة أقدم)، فلا يُقفل شيء من الواجهة. */
export async function getLicenseGate(): Promise<LicenseGate | null> {
  try {
    const response = await fetch("/api/license-gate", { headers: { Accept: "application/json" } });
    if (!response.ok) return null;
    return (await response.json()) as LicenseGate;
  } catch {
    return null;
  }
}

/** «إعادة الفحص»: يسأل الموقع الآن عن حالة هذا الحاسوب. */
export async function refreshLicenseGate(): Promise<LicenseGate | null> {
  try {
    const response = await fetch("/api/license-gate/refresh", { method: "POST", headers: { Accept: "application/json" } });
    if (!response.ok) return null;
    return (await response.json()) as LicenseGate;
  } catch {
    return null;
  }
}
