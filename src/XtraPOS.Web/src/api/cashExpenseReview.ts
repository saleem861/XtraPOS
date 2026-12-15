import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

export type ExpenseReviewStatus = "" | "Active" | "Reversed" | "Reversal";

/** نفقة من الجرار. قيد العكس مبلغه سالب ويشير إلى النفقة التي عكسها (reversalOf). */
export interface ExpenseReviewItem {
  expenseId: string;
  branchId: string;
  branchName: string | null;
  stationNumber: number | null;
  stationName: string | null;
  destinationId: string;
  destination: string;
  amount: number;
  note: string | null;
  userId: string;
  userName: string;
  spentAt: string;
  relayed: boolean;
  reversalOf: string | null;
  reversedBy: string | null;
  reversedAt: string | null;
  reversedByName: string | null;
}

export interface ExpenseReviewSummary {
  count: number;
  total: number;
  reversedCount: number;
  reversed: number;
  net: number;
}

export interface ExpenseReviewList {
  source: "central" | "local";
  notice: string | null;
  canManageAll: boolean;
  canReverse: boolean;
  scopedBranchId: string | null;
  scopedBranchName: string | null;
  truncated: boolean;
  summary: ExpenseReviewSummary;
  items: ExpenseReviewItem[];
  options: {
    destinations: { id: string; name: string }[];
    lists: {
      branches: { id: string; name: string }[];
      stations: { id: string; branchId: string; stationNumber: number; name: string }[];
      users: { id: string; name: string }[];
    };
  };
}

export interface ExpenseReviewFilters {
  from: string;
  to: string;
  branchId: string;
  stationId: string;
  destinationId: string;
  userId: string;
  status: ExpenseReviewStatus;
  search: string;
}

export interface ExpenseReverseResult {
  reversalId: string;
  amount: number;
  onCentral: boolean;
  message: string;
}

/** تاريخ اليوم بتوقيت الجهاز (yyyy-MM-dd). */
export function today(date = new Date()) {
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, "0")}-${String(date.getDate()).padStart(2, "0")}`;
}

export const emptyExpenseFilters = (date = new Date()): ExpenseReviewFilters => ({
  from: today(date),
  to: today(date),
  branchId: "",
  stationId: "",
  destinationId: "",
  userId: "",
  status: "",
  search: "",
});

export function expenseReviewQuery(filters: ExpenseReviewFilters) {
  const params = new URLSearchParams();
  if (filters.from) params.set("from", filters.from);
  if (filters.to) params.set("to", filters.to);
  if (filters.branchId) params.set("branchId", filters.branchId);
  if (filters.stationId) params.set("stationId", filters.stationId);
  if (filters.destinationId) params.set("destinationId", filters.destinationId);
  if (filters.userId) params.set("userId", filters.userId);
  if (filters.status) params.set("status", filters.status);
  if (filters.search.trim()) params.set("search", filters.search.trim());
  return params;
}

/** حالة النفقة كما تظهر في الجدول. */
export function expenseStateText(item: ExpenseReviewItem) {
  if (item.reversalOf) return "قيد عكس";
  if (item.reversedBy) return "معكوسة";
  return "فعّالة";
}

/** زر «عكس» يظهر للنفقة الفعّالة فقط: لا لقيد العكس ولا لنفقة معكوسة. */
export function canReverseItem(item: ExpenseReviewItem) {
  return !item.reversalOf && !item.reversedBy && item.amount > 0;
}

export function money(value: number) {
  return value.toFixed(2);
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (!response.ok) {
    let message = response.status === 403 ? "هذه الشاشة للمشرف والمدير فقط." : fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) message = body.message;
    } catch {
      // نص الخطأ الافتراضي.
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as T;
}

export function createExpenseReviewClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async list(filters: ExpenseReviewFilters) {
      const response = await fetch(`/api/cash-expenses/review?${expenseReviewQuery(filters)}`, { headers });
      return readJson<ExpenseReviewList>(response, "تعذر تحميل النفقات.");
    },
    async reverse(expenseId: string, reason: string) {
      const response = await fetch(`/api/cash-expenses/${encodeURIComponent(expenseId)}/reverse`, {
        method: "POST",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify({ reason: reason.trim() || null }),
      });
      return readJson<ExpenseReverseResult>(response, "تعذر عكس النفقة.");
    },
    async exportExcel(filters: ExpenseReviewFilters) {
      const response = await fetch(`/api/cash-expenses/review/export?${expenseReviewQuery(filters)}`, { headers });
      if (!response.ok) await readJson<never>(response, "تعذر تصدير النفقات.");
      const name = response.headers.get("X-Export-File-Name");
      return { blob: await response.blob(), fileName: name ? decodeURIComponent(name) : "النفقات.xlsx" };
    },
  };
}

export type ExpenseReviewClient = ReturnType<typeof createExpenseReviewClient>;
