import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

/** «أجهزة الشركة» في شاشة الترخيص (للمدير). */
export interface DeviceWorker {
  name: string;
  at: string | null;
  sales: number;
}

export interface AdminDevice {
  posNumber: number;
  name: string;
  branchId: string;
  branchName: string | null;
  kind: "Phone" | "FollowerComputer" | "Computer" | string;
  platform: string | null;
  stopped: boolean;
  /** رُبط ولم يدخل عليه موظف بعد: لا يُحسب من الترخيص. */
  setupPending?: boolean;
  isCurrent: boolean;
  lastSeenAt: string | null;
  lastUser: DeviceWorker | null;
  topUser: DeviceWorker | null;
  /** false: كاونتر فرع رئيسي خارج سجل النقاط، للعرض فقط. */
  managed?: boolean;
}

export interface AdminDeviceList {
  devices: AdminDevice[];
  activityDays: number;
}

export interface DeviceLinkQr {
  ticket: string;
  expiresAt: string;
  origin: string;
}

async function send<T>(session: DeviceSession, url: string, init: RequestInit, fallback: string): Promise<T> {
  let response: Response;
  try {
    response = await fetch(url, {
      ...init,
      headers: { ...deviceHeaders(session), Accept: "application/json", ...(init.body ? { "Content-Type": "application/json" } : {}) },
    });
  } catch {
    throw new SetupClientError("تعذر الاتصال. تأكد من الإنترنت ثم حاول.");
  }
  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      message = body.message?.trim() || fallback;
    } catch {
      message = response.status === 404 ? "أجهزة الشركة غير متاحة في هذه النسخة. حدّث التطبيق." : fallback;
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as T;
}

export const listAdminDevices = (session: DeviceSession) =>
  send<AdminDeviceList>(session, "/api/device-admin", { method: "GET" }, "تعذر قراءة أجهزة الشركة.");

export const renameAdminDevice = (session: DeviceSession, posNumber: number, name: string) =>
  send<unknown>(session, `/api/device-admin/${posNumber}/name`, { method: "PUT", body: JSON.stringify({ name }) }, "تعذر حفظ الاسم.");

/** كاونتر فرع رئيسي (managed=false): رقمه لكل فرع، فيُعرف بالفرع والرقم. */
export const renameBranchStation = (session: DeviceSession, branchId: string, number: number, name: string) =>
  send<unknown>(session, `/api/device-admin/station/${encodeURIComponent(branchId)}/${number}/name`, { method: "PUT", body: JSON.stringify({ name }) }, "تعذر حفظ الاسم.");

export const stopAdminDevice = (session: DeviceSession, posNumber: number) =>
  send<unknown>(session, `/api/device-admin/${posNumber}/stop`, { method: "POST" }, "تعذر فصل الجهاز.");

export const resumeAdminDevice = (session: DeviceSession, posNumber: number) =>
  send<unknown>(session, `/api/device-admin/${posNumber}/resume`, { method: "POST" }, "تعذر إعادة تشغيل الجهاز.");

export const createDeviceLinkQr = (session: DeviceSession) =>
  send<DeviceLinkQr>(session, "/api/device-admin/link-qr", { method: "POST" }, "تعذر إنشاء QR الربط.");

/** رابط QR: يفتح الموقع على الموبايل الجديد على اختيار الفرع، ثم دخول الموظف. */
export function deviceLinkUrl(qr: DeviceLinkQr): string {
  return `${qr.origin.replace(/\/+$/, "")}/?link=${encodeURIComponent(qr.ticket)}`;
}

/** «منذ 5 دقائق»، «منذ 3 ساعات»، «منذ يومين»… */
export function sinceText(at: string | null, now: Date = new Date()): string {
  if (!at) return "";
  const time = new Date(at).getTime();
  if (Number.isNaN(time)) return "";
  const minutes = Math.max(0, Math.round((now.getTime() - time) / 60000));
  if (minutes < 1) return "الآن";
  if (minutes < 60) return minutes === 1 ? "منذ دقيقة" : minutes === 2 ? "منذ دقيقتين" : `منذ ${minutes} دقيقة`;
  const hours = Math.round(minutes / 60);
  if (hours < 24) return hours === 1 ? "منذ ساعة" : hours === 2 ? "منذ ساعتين" : `منذ ${hours} ساعات`;
  const days = Math.round(hours / 24);
  return days === 1 ? "منذ يوم" : days === 2 ? "منذ يومين" : `منذ ${days} يوماً`;
}

export function kindText(device: AdminDevice): string {
  if (device.kind === "Phone") return "موبايل";
  if (device.kind === "FollowerComputer") return "حاسوب تابع";
  return "حاسوب فرع";
}

/** «إعادة تسمية الجهاز» في الإعدادات: هل الاسم متاح في فرع هذا الجهاز؟ */
export interface DeviceNameCheck {
  name: string;
  available: boolean;
  message: string | null;
}

export const checkCurrentDeviceName = (session: DeviceSession, name: string) =>
  send<DeviceNameCheck>(session, `/api/device-admin/current/name?name=${encodeURIComponent(name)}`, { method: "GET" }, "تعذر التحقق من الاسم.");

export const renameCurrentDevice = (session: DeviceSession, name: string) =>
  send<{ name: string }>(session, "/api/device-admin/current/name", { method: "PUT", body: JSON.stringify({ name }) }, "تعذر حفظ الاسم.");

/** نفس تنظيف الخادم: مسافات الأطراف والمسافات المكررة. */
export function cleanDeviceName(name: string): string {
  return name.trim().split(/\s+/).filter(Boolean).join(" ");
}
