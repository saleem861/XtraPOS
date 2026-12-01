import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

/** «ترخيص XtraPOS» على حاسوب الشركة (المسار 2). */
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
    throw new SetupClientError("تعذر الاتصال بخدمة XtraPOS على هذا الحاسوب.");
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
