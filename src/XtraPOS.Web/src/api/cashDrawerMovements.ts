import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

export type DrawerMoveKind = "" | "Transfer" | "Expense" | "SupplierPayment" | "Budget";

/** حركة على جرار نقطة. amount = أثرها على الجرار (سالب خرج، موجب دخل). counted = false لا تمس الجرار. */
export interface DrawerMoveItem {
  moveId: string;
  /** SupplierPayment = دفعة نقدية لتاجر من «دفع التجار» (ليست نفقة). */
  kind: "Transfer" | "Expense" | "SupplierPayment" | "Budget";
  direction: "In" | "Out";
  at: string;
  amount: number;
  counted: boolean;
  branchName: string | null;
  stationNumber: number | null;
  stationName: string | null;
  counterpart: string;
  note: string | null;
  userName: string;
  status: string;
  reference: string | null;
  /** معرّف التحويل أو النفقة أو الميزانية. */
  sourceId: string;
  /** يمكن رفضها: تحويل معلّق، أو نفقة/ميزانية فعّالة. */
  rejectable: boolean;
  /** منها وصولات (فيزا وأوراق) بنفس إشارة المبلغ، للعلم فقط. */
  receipts?: number;
}

export interface DrawerMovesSummary {
  count: number;
  transfersIn: number;
  transfersOut: number;
  expenses: number;
  budgets: number;
  totalIn: number;
  totalOut: number;
  net: number;
  pending: number;
  /** صافي الوصولات داخل الصافي، للعلم فقط. */
  receiptsNet?: number;
  /** دفعات التجار النقدية من الجرار. */
  supplierPayments?: number;
}

export interface DrawerMovesList {
  source: "central" | "local";
  notice: string | null;
  canManageAll: boolean;
  /** «رفض الحركة» للمدير فقط. */
  canReject: boolean;
  branchId: string;
  stationId: string;
  branchName: string | null;
  stationNumber: number | null;
  stationName: string | null;
  truncated: boolean;
  summary: DrawerMovesSummary;
  items: DrawerMoveItem[];
  options: {
    branches: { id: string; name: string }[];
    stations: { id: string; branchId: string; stationNumber: number; name: string }[];
  };
}

export interface DrawerMovesFilters {
  from: string;
  to: string;
  /** فارغ = الفرع والنقطة العاملان على هذا الجهاز (يحددهما الخادم). */
  branchId: string;
  stationId: string;
  kind: DrawerMoveKind;
}

export function today(date = new Date()) {
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, "0")}-${String(date.getDate()).padStart(2, "0")}`;
}

export const emptyDrawerMovesFilters = (date = new Date()): DrawerMovesFilters => ({
  from: today(date),
  to: today(date),
  branchId: "",
  stationId: "",
  kind: "",
});

export function drawerMovesQuery(filters: DrawerMovesFilters) {
  const params = new URLSearchParams();
  if (filters.from) params.set("from", filters.from);
  if (filters.to) params.set("to", filters.to);
  if (filters.branchId) params.set("branchId", filters.branchId);
  if (filters.stationId) params.set("stationId", filters.stationId);
  if (filters.kind) params.set("kind", filters.kind);
  return params;
}

export function moveKindText(item: DrawerMoveItem) {
  if (item.kind === "Transfer") return item.direction === "In" ? "تحويل وارد" : "تحويل صادر";
  if (item.kind === "Expense") return "نفقة";
  if (item.kind === "SupplierPayment") return "دفعة تاجر";
  return "ميزانية";
}

export function moveStatusText(item: DrawerMoveItem) {
  if (item.kind === "Transfer") {
    if (item.direction === "Out") {
      if (item.status === "Pending") return "بانتظار الاستقبال";
      if (item.status === "Accepted") return "مستلَم";
      if (item.status === "Rejected") return "مرفوض (أُرجع)";
      if (item.status === "ReturnSent") return "إرجاع لا يمس الجرار";
    } else {
      if (item.status === "Pending") return "لم يُستلم بعد";
      if (item.status === "Accepted") return "مستلَم";
      if (item.status === "Rejected") return "رفضته النقطة";
    }
  }
  if (item.status === "Reversal") return "قيد عكس";
  if (item.status === "Reversed") return "معكوسة";
  return "فعّالة";
}

/**
 * ملاحظة مكان زر «رفض الحركة» حين لا يُرفض السطر: حركة رُفضت أو عُكست من قبل لا يُعاد رفضها
 * (الرفض مرة ثانية كان يُفهم أنه يُرجع المبلغ مرة أخرى).
 */
export function moveDoneText(item: DrawerMoveItem): string | null {
  if (item.rejectable) return null;
  if (item.kind === "Transfer") {
    if (item.status === "Rejected") return "تم رفض الحركة وعكسها";
    if (item.status === "ReturnSent" || (item.direction === "In" && isReturnMove(item))) return "مبلغ مُرجَع من تحويل مرفوض، لا يُرفض";
    return null;
  }
  if (item.status === "Reversed") return "تم رفض الحركة وعكسها";
  if (item.kind === "SupplierPayment") return item.status === "Active" ? "تُلغى من «رصيد التاجر»" : null;
  if (item.status === "Reversal") return "قيد عكس لحركة مرفوضة";
  return null;
}

function isReturnMove(item: DrawerMoveItem) {
  return item.counterpart.includes("(إرجاع تحويل مرفوض)");
}

/** تحويل جديد أُرسل بـ«إعادة إرسال» لمبلغ مُرجَع: ليس هو التحويل المرفوض نفسه. */
export function isResentMove(item: DrawerMoveItem) {
  return item.kind === "Transfer" && !isReturnMove(item) && item.status !== "ReturnSent" && (item.note ?? "").startsWith("إرجاع تحويل مرفوض");
}

export function money(value: number) {
  return value.toFixed(2);
}

/** المبلغ بإشارته: «+120.00» دخل الجرار، «−120.00» خرج منه. */
export function signedMoney(value: number) {
  if (value > 0) return `+${money(value)}`;
  if (value < 0) return `−${money(-value)}`;
  return money(0);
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

export function createDrawerMovesClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async list(filters: DrawerMovesFilters) {
      const response = await fetch(`/api/cash-drawer/movements?${drawerMovesQuery(filters)}`, { headers });
      return readJson<DrawerMovesList>(response, "تعذر تحميل حركات الجرار.");
    },
    async reject(item: DrawerMoveItem, reason: string) {
      const response = await fetch("/api/cash-drawer/movements/reject", {
        method: "POST",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify({ kind: item.kind, id: item.sourceId, reason: reason.trim() }),
      });
      return readJson<{ message: string }>(response, "تعذر رفض الحركة.");
    },
    async exportExcel(filters: DrawerMovesFilters) {
      const response = await fetch(`/api/cash-drawer/movements/export?${drawerMovesQuery(filters)}`, { headers });
      if (!response.ok) await readJson<never>(response, "تعذر تصدير حركات الجرار.");
      const name = response.headers.get("X-Export-File-Name");
      return { blob: await response.blob(), fileName: name ? decodeURIComponent(name) : "حركات-الجرار.xlsx" };
    },
  };
}

/** ما يحدث عند رفض الحركة، كما يُشرح في نافذة التأكيد. */
export function rejectEffectText(item: DrawerMoveItem) {
  if (item.kind === "Transfer") {
    return "يُرفض التحويل ولا تستلمه النقطة المستلمة، ويظهر المبلغ في «استقبال» عند النقطة المرسلة، ويعود إلى جرارها حين تستلمه.";
  }
  const what = item.kind === "Expense" ? "نفقة" : "ميزانية";
  return `يُسجَّل قيد ${what} معاكس بنفس المبلغ على نفس النقطة، فيعود المبلغ إلى جرارها. الحركة الأصلية تبقى ولا تُحذف.`;
}
