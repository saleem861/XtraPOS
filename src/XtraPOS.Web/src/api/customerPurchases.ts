import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

export type StarTrend = "Up" | "Down" | "Steady" | "New" | "Inactive";

export interface StarStanding {
  stars: number;
  windowDays: number;
  windowTotal: number;
  previousTotal: number;
  trend: StarTrend;
  changePercent: number | null;
  nextStarAt: number | null;
  neededForNext: number | null;
  thresholdsAreDefault: boolean;
}

/** سطر صنف واحد من فواتير الزبون؛ النقر المزدوج عليه يفتح فاتورته. */
export interface PurchaseLine {
  lineId: string;
  /** فاتورة VellPOS؛ null لسطر من أرشيف النظام القديم. */
  saleId: string | null;
  /** سطر من النظام القديم (قبل VellPOS): تُفتح فاتورته من الأرشيف. */
  legacy?: boolean;
  legacyInvoiceId?: number | null;
  saleNumber: number;
  completedAt: string | null;
  branchName: string | null;
  stationNumber: number | null;
  stationName: string | null;
  cashier: string;
  itemNumber: string;
  itemName: string;
  quantity: number;
  unitPrice: number;
  total: number;
  earn: number | null;
}

export interface PurchasesPage {
  source: "central" | "local";
  notice: string | null;
  customer: { customerId: string; customerNumber: string | null; name: string; phone: string | null };
  seeTotals: boolean;
  totals: {
    count: number;
    /** عدد أسطر الأصناف المطابقة (الصفحات تُعدّ بها). */
    lineCount: number;
    salesTotal: number | null;
    earnTotal: number | null;
    itemNumber: string | null;
    itemName: string | null;
    itemQuantity: number | null;
    itemTotal: number | null;
  };
  stars: StarStanding | null;
  skip: number;
  hasMore: boolean;
  lines: PurchaseLine[];
}

export interface StarThresholds {
  windowDays: number;
  oneStar: number;
  twoStars: number;
  threeStars: number;
  fourStars: number;
  fiveStars: number;
  isDefault: boolean;
  updatedAt: string | null;
  updatedByName: string | null;
}

export interface PurchaseFilters {
  from: string;
  to: string;
  item: string;
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (response.status === 403) throw new SetupClientError("لا تملك صلاحية هذه الشاشة.");
  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) message = body.message;
    } catch {
      message = fallback;
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as T;
}

/** عدد الأسطر في الصفحة الواحدة (صفحات مرقّمة، لا تحميل كل شيء مرة واحدة). */
export const PURCHASES_PAGE_SIZE = 50;

export function pageCount(lineCount: number) {
  return Math.max(1, Math.ceil(lineCount / PURCHASES_PAGE_SIZE));
}

/** أرقام الصفحات الظاهرة: الأولى والأخيرة وما حول الحالية، و0 مكان الفراغ «…». */
export function pageNumbers(current: number, total: number): number[] {
  const wanted = new Set([1, total, current - 1, current, current + 1]);
  if (current <= 3) [2, 3, 4].forEach((value) => wanted.add(value));
  if (current >= total - 2) [total - 3, total - 2, total - 1].forEach((value) => wanted.add(value));
  const sorted = [...wanted].filter((value) => value >= 1 && value <= total).sort((a, b) => a - b);
  const result: number[] = [];
  sorted.forEach((value, index) => {
    if (index > 0 && value - sorted[index - 1] > 1) result.push(0);
    result.push(value);
  });
  return result;
}

export function createCustomerPurchasesClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async page(customerId: string, filters: PurchaseFilters, skip: number) {
      const params = new URLSearchParams({ skip: String(skip), take: String(PURCHASES_PAGE_SIZE) });
      if (filters.from) params.set("from", filters.from);
      if (filters.to) params.set("to", filters.to);
      if (filters.item.trim()) params.set("item", filters.item.trim());
      const response = await fetch(`/api/customers/${encodeURIComponent(customerId)}/purchases?${params}`, { headers });
      return readJson<PurchasesPage>(response, "تعذر تحميل مشتريات الزبون.");
    },
    /** تفاصيل فاتورة من أرشيف النظام القديم. */
    async legacyInvoice(invoiceId: number) {
      const response = await fetch(`/api/customers/legacy-invoices/${encodeURIComponent(String(invoiceId))}`, { headers });
      return readJson<Record<string, unknown>>(response, "تعذر فتح الفاتورة.");
    },
    async thresholds() {
      const response = await fetch("/api/customers/star-thresholds", { headers });
      return readJson<{ thresholds: StarThresholds; canManage: boolean }>(response, "تعذر قراءة حدود النجوم.");
    },
    async saveThresholds(value: Omit<StarThresholds, "isDefault" | "updatedAt" | "updatedByName">) {
      const response = await fetch("/api/customers/star-thresholds", {
        method: "PUT",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify(value),
      });
      return readJson<{ thresholdId: string; relayed: boolean; message: string }>(response, "تعذر حفظ حدود النجوم.");
    },
  };
}

/** النجوم بعدد ثابت 5: الممتلئة ثم الفارغة. */
export function starGlyphs(stars: number) {
  const full = Math.max(0, Math.min(5, Math.round(stars)));
  return "★".repeat(full) + "☆".repeat(5 - full);
}

export function trendText(standing: StarStanding) {
  switch (standing.trend) {
    case "Up": return `في تقدم ${standing.changePercent != null ? `+${standing.changePercent}%` : ""}`.trim();
    case "Down": return `في تأخر ${standing.changePercent != null ? `${standing.changePercent}%` : ""}`.trim();
    case "Steady": return "ثابت";
    case "New": return "زبون جديد في هذه الفترة";
    default: return "لا مشتريات في الفترتين الأخيرتين";
  }
}

/** يدمج صفحة جديدة دون تكرار السطر نفسه. */
export function appendPage(current: PurchaseLine[], next: PurchaseLine[]) {
  const seen = new Set(current.map((line) => line.lineId));
  return [...current, ...next.filter((line) => !seen.has(line.lineId))];
}

/** نقرتان على السطر نفسه خلال هذه المدة = نقر مزدوج (يعمل باللمس على الموبايل أيضاً). */
export const DOUBLE_TAP_MS = 450;
