import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";
import { BACKGROUND_HEADER } from "../components/waitingActivity";

/** «أهداف البائعين» و«ملاحظات الزبائن» (المالك 19 ديسمبر 2026). */
export type TargetMetric = "ItemQty" | "SalesTotal" | "MemberLink" | "MemberRegister" | "CustomerNotes" | "DrawerMatch" | "OfferCount";
export type TargetScope = "Shift" | "Employee";
export type TargetShift = "Morning" | "Evening" | "All";

export const METRICS: { id: TargetMetric; label: string; hint: string }[] = [
  { id: "ItemQty", label: "كمية مبيعات صنف", hint: "ابحث عن الصنف وحدده، ثم أدخل الكمية الهدف" },
  { id: "SalesTotal", label: "مجموع مبيعات الشيفت", hint: "المجموع الهدف بالشيكل" },
  { id: "MemberLink", label: "ربط عضوية زبائن", hint: "عدد الزبائن الحاليين الذين تُربط عضويتهم" },
  { id: "MemberRegister", label: "تسجيل عضوية زبائن", hint: "عدد الزبائن الجدد المسجلين بعضوية" },
  { id: "CustomerNotes", label: "تسجيل ملاحظات من الزبائن", hint: "عدد الملاحظات المطلوب تقييدها" },
  { id: "DrawerMatch", label: "صحة عد الجرار", hint: "عدد مرات صحة العد" },
  { id: "OfferCount", label: "عدد العروض المبيوعة", hint: "عدد الحزم المبيوعة (بعد خصم المرتجع)" },
];

export const SHIFTS: { id: TargetShift; label: string }[] = [
  { id: "All", label: "الكل" },
  { id: "Morning", label: "الشيفت الصباحي" },
  { id: "Evening", label: "الشيفت المسائي" },
];

export function metricLabel(metric: string): string {
  return METRICS.find((entry) => entry.id === metric)?.label ?? metric;
}

export interface SalesTarget {
  targetId: string;
  scopeType: TargetScope;
  shiftKind: TargetShift | null;
  userId: string | null;
  userName: string | null;
  metric: TargetMetric;
  metricLabel: string;
  itemId: string | null;
  itemNumber: string | null;
  itemName: string | null;
  targetValue: number;
  startDate: string;
  endDate: string;
}

export interface TargetEmployee {
  userId: string;
  name: string;
  employeeNumber: string | null;
}

export interface TargetsConfig {
  today: string;
  eveningStart: string;
  targets: SalesTarget[];
  employees: TargetEmployee[];
  /** العروض العاملة أو القادمة، لهدف «عدد العروض المبيوعة». */
  offers?: { offerId: string; name: string; startDate: string; endDate: string }[];
}

export interface TargetDraft {
  targetId?: string;
  scopeType: TargetScope;
  shiftKind: TargetShift | null;
  userId: string | null;
  metric: TargetMetric;
  itemId: string | null;
  offerId?: string | null;
  targetValue: number;
  startDate: string;
  endDate: string;
}

export interface ItemHit {
  itemId: string;
  itemNumber: string;
  itemName: string | null;
}

export interface ProgressItem {
  targetId: string;
  metric: TargetMetric;
  label: string;
  scope: string;
  target: number;
  actual: number;
  percent: number;
}

export interface TargetProgress {
  available: boolean;
  shift: string | null;
  items: ProgressItem[];
}

export interface ReportRow {
  targetId: string;
  date: string;
  metric: TargetMetric;
  label: string;
  scopeType: TargetScope;
  shift: string | null;
  branchName: string | null;
  userId: string | null;
  userName: string | null;
  target: number;
  actual: number;
  /** لهدف العروض فقط: مبيعات العروض وربحها (الربح مع صلاحية «مشاهدة الأرباح»). */
  offerSales?: number | null;
  offerProfit?: number | null;
  percent: number;
  achieved: boolean;
}

export interface TargetsReport {
  from: string;
  to: string;
  eveningStart: string;
  targets: SalesTarget[];
  rows: ReportRow[];
}

export type FeedbackKind = "Quality" | "Price";

export interface FeedbackDraft {
  kind: FeedbackKind;
  itemId: string | null;
  itemNumber: string;
  itemName: string;
  requestedPrice: number | null;
  qualityIssue: string;
  customerId: string | null;
  customerNumber: string;
  customerName: string;
}

export interface FeedbackRow {
  feedbackId: string;
  branchName: string | null;
  userName: string | null;
  kind: FeedbackKind;
  itemNumber: string | null;
  itemName: string | null;
  requestedPrice: number | null;
  qualityIssue: string | null;
  customerNumber: string | null;
  customerName: string | null;
  status: "Open" | "Done";
  actionTaken: string | null;
  actionByName: string | null;
  actionAt: string | null;
  createdAt: string;
}

export interface FeedbackAlerts {
  available: boolean;
  open: number;
  quality: number;
  price: number;
  latestAt: string | null;
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) message = body.message;
    } catch {
      message = response.status === 403 ? "ليست لديك صلاحية لهذه الشاشة." : response.status === 404 ? "حدّث برنامج هذا الجهاز لاستخدام هذه الشاشة." : fallback;
    }
    throw Object.assign(new SetupClientError(message), { status: response.status });
  }
  return (await response.json()) as T;
}

export function createSalesTargetsClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  const json = { ...headers, "Content-Type": "application/json" };
  return {
    async config() {
      return readJson<TargetsConfig>(await fetch("/api/seller-targets", { headers }), "تعذر تحميل الأهداف.");
    },
    async save(draft: TargetDraft) {
      return readJson<TargetsConfig>(await fetch("/api/seller-targets", { method: "POST", headers: json, body: JSON.stringify(draft) }), "تعذر حفظ الهدف.");
    },
    async remove(targetId: string) {
      return readJson<TargetsConfig>(await fetch(`/api/seller-targets/${targetId}`, { method: "DELETE", headers }), "تعذر حذف الهدف.");
    },
    async saveEveningStart(eveningStart: string) {
      return readJson<TargetsConfig>(await fetch("/api/seller-targets/settings", { method: "PUT", headers: json, body: JSON.stringify({ eveningStart }) }), "تعذر حفظ بداية الشيفت المسائي.");
    },
    async searchItems(query: string) {
      return readJson<{ items: ItemHit[] }>(await fetch(`/api/seller-targets/items?q=${encodeURIComponent(query)}`, { headers }), "تعذر البحث عن الصنف.");
    },
    async report(from: string, to: string) {
      return readJson<TargetsReport>(await fetch(`/api/seller-targets/report?from=${from}&to=${to}`, { headers }), "تعذر تحميل نتائج الأهداف.");
    },
    /** طلب خلفي دوري لمؤشر شاشة البيع؛ null = لا مؤشر (برنامج أقدم أو بلا صلاحية). */
    async progress(): Promise<TargetProgress | null> {
      const response = await fetch("/api/seller-targets/progress", { headers: { ...headers, [BACKGROUND_HEADER]: "1" } });
      if (response.status === 401 || response.status === 403 || response.status === 404) return null;
      if (!response.ok) throw new Error("targets progress");
      const body = (await response.json()) as Partial<TargetProgress> | null;
      return { available: Boolean(body?.available), shift: body?.shift ?? null, items: Array.isArray(body?.items) ? body.items : [] };
    },
    async createFeedback(draft: FeedbackDraft) {
      return readJson<{ feedbackId: string }>(await fetch("/api/customer-feedback", { method: "POST", headers: json, body: JSON.stringify(draft) }), "تعذر حفظ الملاحظة.");
    },
    async listFeedback(status?: "Open" | "Done") {
      return readJson<{ allBranches: boolean; rows: FeedbackRow[] }>(await fetch(`/api/customer-feedback${status ? `?status=${status}` : ""}`, { headers }), "تعذر تحميل شكاوى الزبائن.");
    },
    async resolveFeedback(feedbackId: string, action: string) {
      return readJson<{ allBranches: boolean; rows: FeedbackRow[] }>(
        await fetch(`/api/customer-feedback/${feedbackId}/resolve`, { method: "POST", headers: json, body: JSON.stringify({ action }) }),
        "تعذر حفظ الإجراء.");
    },
    async feedbackAlerts(): Promise<FeedbackAlerts | null> {
      const response = await fetch("/api/customer-feedback/alerts", { headers: { ...headers, [BACKGROUND_HEADER]: "1" } });
      if (response.status === 401 || response.status === 403 || response.status === 404) return null;
      if (!response.ok) throw new Error("feedback alerts");
      const body = (await response.json()) as Partial<FeedbackAlerts> | null;
      return {
        available: Boolean(body?.available),
        open: Number(body?.open ?? 0),
        quality: Number(body?.quality ?? 0),
        price: Number(body?.price ?? 0),
        latestAt: body?.latestAt ?? null,
      };
    },
  };
}

export type SalesTargetsClient = ReturnType<typeof createSalesTargetsClient>;

/** تاريخ محلي «yyyy-mm-dd». */
export function isoDate(date: Date): string {
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

export function addDays(iso: string, days: number): string {
  const [year, month, day] = iso.split("-").map(Number);
  return isoDate(new Date(year, month - 1, day + days));
}

/** لون المؤشر حسب النسبة: أخضر عند الوصول، كهرماني فوق النصف، أحمر دون ذلك. */
export function progressTone(percent: number): "done" | "mid" | "low" {
  if (percent >= 100) return "done";
  if (percent >= 50) return "mid";
  return "low";
}

export function formatTargetValue(metric: string, value: number): string {
  return metric === "SalesTotal"
    ? `₪ ${value.toLocaleString("en-US", { maximumFractionDigits: 2 })}`
    : value.toLocaleString("en-US", { maximumFractionDigits: 2 });
}

/** وصف من يُطبَّق عليه الهدف. */
export function targetWho(target: Pick<SalesTarget, "scopeType" | "shiftKind" | "userName">): string {
  if (target.scopeType === "Shift") {
    return target.shiftKind === "Morning" ? "الشيفت الصباحي" : target.shiftKind === "Evening" ? "الشيفت المسائي" : "كل شيفت";
  }
  return target.userName ? `الموظف ${target.userName}` : "كل موظف";
}

/** حدث جديد للشكاوى: يصل بعد آخر ما رآه المستخدم على هذا الجهاز. */
export function isNewComplaint(latestAt: string | null, seenAt: string | null): boolean {
  if (!latestAt) return false;
  if (!seenAt) return true;
  return new Date(latestAt).getTime() > new Date(seenAt).getTime();
}

export const COMPLAINTS_CHANGED = "xtrapos-complaints-changed";
export const TARGETS_CHANGED = "xtrapos-targets-changed";
