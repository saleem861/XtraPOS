import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

export type RegisterKind = "Supplier" | "Expense" | "Refund" | "Budget" | "Transfer";
export type RegisterMethod = "Cash" | "Cheque" | "ExternalCheque" | "Prepaid";

/** دفعة واحدة، بمبلغ موجب دائماً. internal = المال ما زال داخل الشركة (ميزانية أو تحويل نقاط). */
export interface RegisterItem {
  id: string;
  kind: RegisterKind;
  method: RegisterMethod;
  /** yyyy-mm-dd. */
  date: string;
  createdAt: string;
  party: string;
  amount: number;
  cancelled: boolean;
  internal: boolean;
  branchName?: string | null;
  point?: string | null;
  userName?: string | null;
  chequeNumber?: string | null;
  bankName?: string | null;
  dueDate?: string | null;
  chequeSource?: string | null;
  receiverName?: string | null;
  note?: string | null;
  reference?: string | null;
  cancelledBy?: string | null;
  cancelReason?: string | null;
  hasImage: boolean;
  invoices: { invoiceNumber: number | null; amount: number }[];
}

export interface RegisterSummary {
  count: number;
  total: number;
  cash: number;
  cheques: number;
  externalCheques: number;
  upcomingCount: number;
  upcoming: number;
  internalCount: number;
  internal: number;
  cancelledCount: number;
  cancelled: number;
}

export interface PaymentRegister {
  total: number;
  truncated: boolean;
  /** false = الفترة أكبر من أن تُقرأ كلها، فالإجماليات ناقصة. */
  totalsComplete: boolean;
  /** all = كل الأنواع والفروع، branch = دفعات التجار وحركات فرعه، suppliers = دفعات التجار فقط. */
  scope: "all" | "branch" | "suppliers";
  summary: RegisterSummary;
  items: RegisterItem[];
  options: { branches: string[]; banks: string[]; points: string[]; users: string[] };
}

export interface RegisterFilters {
  from: string;
  to: string;
  /** "" = حسب تاريخ الدفع، Due = حسب استحقاق الشيك. */
  dateBy: "" | "Due";
  kind: "" | RegisterKind | "External" | "Internal";
  method: "" | "Cash" | "Cheque" | "ExternalCheque";
  cheque: string;
  bank: string;
  due: "" | "Upcoming" | "Passed";
  search: string;
  branch: string;
  point: string;
  user: string;
  status: "" | "Active" | "Cancelled";
  min: string;
  max: string;
}

export function isoDay(date = new Date()): string {
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, "0")}-${String(date.getDate()).padStart(2, "0")}`;
}

/** الافتراض: من أول الشهر حتى اليوم. */
export const defaultRegisterFilters = (now = new Date()): RegisterFilters => ({
  from: `${isoDay(now).slice(0, 8)}01`,
  to: isoDay(now),
  dateBy: "",
  kind: "",
  method: "",
  cheque: "",
  bank: "",
  due: "",
  search: "",
  branch: "",
  point: "",
  user: "",
  status: "",
  min: "",
  max: "",
});

const latin = (text: string) => text.replace(/[٠-٩]/g, (digit) => String(digit.charCodeAt(0) - 0x0660)).replace(/٫/g, ".");

/** مبلغ من الخانة: رقم موجب أو لا شيء (النص الناقص مثل «12.» يُهمل حتى يكتمل). */
function amountText(text: string): string {
  const clean = latin(text).replace(/[\s,]/g, "");
  return /^\d+(\.\d+)?$/.test(clean) ? clean : "";
}

export function registerQuery(filters: RegisterFilters): URLSearchParams {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(filters) as [keyof RegisterFilters, string][]) {
    const text = key === "min" || key === "max" ? amountText(value) : value.trim();
    if (text) params.set(key, text);
  }
  return params;
}

export const KIND_TEXT: Record<RegisterKind, string> = {
  Supplier: "دفعة تاجر",
  Expense: "نفقة",
  Refund: "مرتجع زبون",
  Budget: "ميزانية",
  Transfer: "تحويل نقاط",
};

export const isCheque = (item: Pick<RegisterItem, "method">) => item.method === "Cheque" || item.method === "ExternalCheque";

export function methodText(method: RegisterMethod): string {
  if (method === "Cheque") return "شيك";
  if (method === "ExternalCheque") return "شيك خارجي";
  return "نقدي";
}

export type RegisterState = "cancelled" | "upcoming" | "due" | "paid";

/** يوم الاستحقاق نفسه يُعد مستحقاً. */
export function registerState(item: RegisterItem, today = isoDay()): RegisterState {
  if (item.cancelled) return "cancelled";
  if (!isCheque(item) || !item.dueDate) return "paid";
  return item.dueDate > today ? "upcoming" : "due";
}

export const STATE_TEXT: Record<RegisterState, string> = {
  cancelled: "ملغاة",
  upcoming: "لم يستحق بعد",
  due: "مستحق",
  paid: "مدفوعة",
};

async function failure(response: Response, fallback: string): Promise<never> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  let message = fallback;
  try {
    const body = (await response.json()) as { message?: string };
    if (body.message?.trim()) message = body.message;
  } catch {
    // نص الخطأ الافتراضي.
  }
  throw new SetupClientError(message);
}

export function createPaymentRegisterClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async list(filters: RegisterFilters): Promise<PaymentRegister> {
      const response = await fetch(`/api/purchases/payments/register?${registerQuery(filters)}`, { headers });
      if (!response.ok) return failure(response, "تعذر تحميل الدفعات.");
      return (await response.json()) as PaymentRegister;
    },
    async exportExcel(filters: RegisterFilters) {
      const response = await fetch(`/api/purchases/payments/register/export?${registerQuery(filters)}`, { headers });
      if (!response.ok) return failure(response, "تعذر تصدير الدفعات.");
      const name = response.headers.get("X-Export-File-Name");
      return { blob: await response.blob(), fileName: name ? decodeURIComponent(name) : "الدفعات.xlsx" };
    },
  };
}
