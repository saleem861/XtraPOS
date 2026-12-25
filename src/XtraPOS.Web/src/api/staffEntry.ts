import type { CurrentUser, DeviceSession } from "../types/setup";
import type { Pairing } from "./centralHost";
import { deviceHeaders, SetupClientError } from "./client";

// دخول الموظف من الموبايل برقمه ورسالة واتساب منه (المالك 26 ديسمبر 2026). الخادم: CentralHost/StaffPhoneEntryEndpoints.cs.

/** عنوان الدخول برقم الموبايل من تطبيق VELLPOS. */
export const staffEntryUrl = "/?staff=1";

export interface StaffEntry {
  id: string;
  link: string;
}

export interface StaffCompany extends Pairing {
  companyName: string;
  joinCode: string;
}

export interface StaffEntryCheck {
  status: "Pending" | "NoNumber" | "Mismatch" | "Unknown" | "Ready";
  companies: StaffCompany[];
}

const pendingKey = "vellpos-staff-entry";
/** مهلة الخادم: عشر دقائق للرسالة، ثم عشر لإكمال الدخول. */
const pendingLifetimeMs = 20 * 60 * 1000;

export function staffEntryFromUrl(): boolean {
  return new URLSearchParams(window.location.search).has("staff");
}

/** الدخول الذي بدأ ولم يكتمل: قد يُغلق الهاتف الصفحة أثناء فتح واتساب. */
export function staffEntryPending(): StaffEntry | null {
  try {
    const saved = JSON.parse(localStorage.getItem(pendingKey) ?? "null") as (StaffEntry & { at: number }) | null;
    return saved?.id && saved.link && Date.now() - saved.at < pendingLifetimeMs ? { id: saved.id, link: saved.link } : null;
  } catch {
    return null;
  }
}

export function clearStaffEntry(): void {
  try {
    localStorage.removeItem(pendingKey);
  } catch {
    // بلا تخزين: لا شيء محفوظ أصلاً.
  }
}

/** انتهت مهلة هذا الدخول أو استُعمل: يبدأ من جديد. */
export class StaffEntryExpiredError extends SetupClientError {}

async function post<T>(url: string, body: unknown, headers: HeadersInit = {}): Promise<T> {
  let response: Response;
  try {
    response = await fetch(url, { method: "POST", headers: { "Content-Type": "application/json", Accept: "application/json", ...headers }, body: JSON.stringify(body) });
  } catch {
    throw new SetupClientError("لا يوجد اتصال بالإنترنت. تأكد منه ثم أعد المحاولة.");
  }
  const answer = await response.json().catch(() => null) as (T & { message?: string }) | null;
  if (response.ok && answer) return answer;
  const message = answer?.message ?? "تعذر الدخول الآن. أعد المحاولة.";
  throw response.status === 410 ? new StaffEntryExpiredError(message) : new SetupClientError(message);
}

export async function startStaffEntry(phone: string): Promise<StaffEntry> {
  const { id, link } = await post<StaffEntry>("/api/central-host/staff-entry", { phone });
  try {
    localStorage.setItem(pendingKey, JSON.stringify({ id, link, at: Date.now() }));
  } catch {
    // بلا تخزين: يكتمل الدخول ما دامت الصفحة مفتوحة.
  }
  return { id, link };
}

/** هل وصلت الرسالة؟ هاتف غير مربوط يأخذ معها شركته وفروعه المسموحة. */
export function checkStaffEntry(id: string, linked: boolean): Promise<StaffEntryCheck> {
  return post(`/api/central-host/staff-entry/${id}`, { linked });
}

/** null: الموظف مدير النظام، فيلزم كلمة مروره أيضاً. */
export async function staffLogin(session: DeviceSession, id: string, password?: string): Promise<CurrentUser | null> {
  const answer = await post<{ user?: CurrentUser }>("/api/central-host/auth/login/whatsapp", { entryId: id, password }, deviceHeaders(session));
  return answer.user ?? null;
}
