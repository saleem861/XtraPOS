import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

export type BudgetReviewStatus = "" | "Active" | "Reversed" | "Reversal";

/** ميزانية من الجرار. قيد العكس مبلغه سالب ويشير إلى الميزانية التي عكسها (reversalOf). */
export interface BudgetReviewItem {
  budgetId: string;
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
  paidAt: string;
  relayed: boolean;
  reversalOf: string | null;
  reversedBy: string | null;
  reversedAt: string | null;
  reversedByName: string | null;
}

export interface BudgetReviewSummary {
  count: number;
  total: number;
  reversedCount: number;
  reversed: number;
  net: number;
}

export interface BudgetReviewList {
  source: "central" | "local";
  notice: string | null;
  canManageAll: boolean;
  canReverse: boolean;
  scopedBranchId: string | null;
  scopedBranchName: string | null;
  truncated: boolean;
  summary: BudgetReviewSummary;
  items: BudgetReviewItem[];
  options: {
    destinations: { id: string; name: string }[];
    lists: {
      branches: { id: string; name: string }[];
      stations: { id: string; branchId: string; stationNumber: number; name: string }[];
      users: { id: string; name: string }[];
    };
  };
}

export interface BudgetReviewFilters {
  from: string;
  to: string;
  branchId: string;
  stationId: string;
  destinationId: string;
  userId: string;
  status: BudgetReviewStatus;
  search: string;
}

export interface BudgetReverseResult {
  reversalId: string;
  amount: number;
  onCentral: boolean;
  message: string;
}

/** تاريخ اليوم بتوقيت الجهاز (yyyy-MM-dd). */
export function today(date = new Date()) {
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, "0")}-${String(date.getDate()).padStart(2, "0")}`;
}

export const emptyBudgetFilters = (date = new Date()): BudgetReviewFilters => ({
  from: today(date),
  to: today(date),
  branchId: "",
  stationId: "",
  destinationId: "",
  userId: "",
  status: "",
  search: "",
});

export function budgetReviewQuery(filters: BudgetReviewFilters) {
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

/** حالة الميزانية كما تظهر في الجدول. */
export function budgetStateText(item: BudgetReviewItem) {
  if (item.reversalOf) return "قيد عكس";
  if (item.reversedBy) return "معكوسة";
  return "فعّالة";
}

/** زر «عكس» يظهر للميزانية الفعّالة فقط: لا لقيد العكس ولا لميزانية معكوسة. */
export function canReverseItem(item: BudgetReviewItem) {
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

export function createBudgetReviewClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async list(filters: BudgetReviewFilters) {
      const response = await fetch(`/api/cash-budgets/review?${budgetReviewQuery(filters)}`, { headers });
      return readJson<BudgetReviewList>(response, "تعذر تحميل الميزانيات.");
    },
    async reverse(budgetId: string, reason: string) {
      const response = await fetch(`/api/cash-budgets/${encodeURIComponent(budgetId)}/reverse`, {
        method: "POST",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify({ reason: reason.trim() || null }),
      });
      return readJson<BudgetReverseResult>(response, "تعذر عكس الميزانية.");
    },
    async exportExcel(filters: BudgetReviewFilters) {
      const response = await fetch(`/api/cash-budgets/review/export?${budgetReviewQuery(filters)}`, { headers });
      if (!response.ok) await readJson<never>(response, "تعذر تصدير الميزانيات.");
      const name = response.headers.get("X-Export-File-Name");
      return { blob: await response.blob(), fileName: name ? decodeURIComponent(name) : "الميزانيات.xlsx" };
    },
  };
}

export type BudgetReviewClient = ReturnType<typeof createBudgetReviewClient>;
