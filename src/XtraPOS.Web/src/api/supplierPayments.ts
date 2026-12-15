import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";
import { parseAmount, round4 } from "./purchases";

export type InvoiceSettlement = "Unpaid" | "Partial" | "Paid";

export const SETTLEMENT_TEXT: Record<InvoiceSettlement, string> = {
  Unpaid: "غير مسدّدة",
  Partial: "جزئية",
  Paid: "مسدّدة",
};

export interface StatementInvoice {
  invoiceId: string;
  invoiceNumber: number | null;
  supplierInvoiceNumber?: string;
  invoiceDate?: string;
  total: number;
  allocated: number;
  remaining: number;
  status: InvoiceSettlement;
}

export interface Bank {
  bankId: string;
  name: string;
  lastChequeNumber?: string;
  nextChequeNumber?: string;
}

export interface PaymentAllocationLine {
  invoiceId: string;
  invoiceNumber?: number;
  amount: number;
}

export interface SupplierPayment {
  paymentId: string;
  amount: number;
  paymentDate: string;
  dueDate?: string;
  chequeNumber?: string;
  bankName?: string;
  receiverName?: string;
  status: "Active" | "Reversed";
  createdByName?: string;
  createdAt: string;
  reversedByName?: string;
  reversedAt?: string;
  reverseReason?: string;
  /** Cheque، أو Cash / Prepaid لدفعات النظام القديم. */
  method?: string;
  allocations: PaymentAllocationLine[];
}

export interface SupplierStatement {
  supplierName: string;
  balance: number;
  onAccount: number;
  invoices: StatementInvoice[];
  payments: SupplierPayment[];
  banks: Bank[];
}

export interface PayRequest {
  clientRequestId: string;
  supplierName: string;
  bankId: string;
  chequeNumber: string;
  paymentDate: string;
  dueDate: string;
  amount: number;
  receiverName: string;
  allowOnAccount: boolean;
  allocations: { invoiceId: string; amount: number }[];
}

export interface PayResult {
  paymentId: string;
  replay: boolean;
  amount: number;
  chequeNumber?: string;
  balance: number;
}

/**
 * توزيع مبلغ على الفواتير الأقدم أولاً، كل فاتورة حتى متبقيها.
 * `only` يحصر التوزيع بفواتير محددة (المحدَّدة بالمربعات)، وإلا تُوزَّع على كل الفواتير غير المسدّدة.
 * الفواتير تصل مرتبة من الخادم الأقدم أولاً.
 */
export function allocateOldestFirst(invoices: StatementInvoice[], amount: number, only?: ReadonlySet<string>): Record<string, number> {
  const result: Record<string, number> = {};
  let left = round4(amount);
  if (!(left > 0)) return result;
  for (const invoice of invoices) {
    if (left <= 0) break;
    if (only && !only.has(invoice.invoiceId)) continue;
    if (invoice.remaining <= 0) continue;
    const part = round4(Math.min(left, invoice.remaining));
    result[invoice.invoiceId] = part;
    left = round4(left - part);
  }
  return result;
}

export function allocationsTotal(allocations: Record<string, number>): number {
  return round4(Object.values(allocations).reduce((sum, value) => sum + value, 0));
}

/** نص الخانة المخصصة لفاتورة: يُقبل الفارغ كصفر، ولا يتجاوز المتبقي. */
export function allocationError(text: string, remaining: number): string {
  if (!text.trim()) return "";
  const value = parseAmount(text);
  if (value === null || value <= 0) return "أدخل مبلغاً أكبر من صفر.";
  if (value > remaining) return "أكبر من المتبقي على الفاتورة.";
  return "";
}

/** بعد الدفع يتحول تاريخ الشيك شهراً واحداً. نهاية الشهر تبقى نهاية الشهر (31 يناير ← 28 فبراير). */
export function nextMonth(isoDate: string): string {
  const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(isoDate);
  if (!match) return isoDate;
  const year = Number(match[1]);
  const month = Number(match[2]);
  const day = Number(match[3]);
  const targetMonthIndex = month; // 0-based index of next month
  const lastDay = new Date(Date.UTC(year, targetMonthIndex + 1, 0)).getUTCDate();
  const next = new Date(Date.UTC(year, targetMonthIndex, Math.min(day, lastDay)));
  return `${next.getUTCFullYear()}-${String(next.getUTCMonth() + 1).padStart(2, "0")}-${String(next.getUTCDate()).padStart(2, "0")}`;
}

/** رقم الشيك التالي كما يقترحه الخادم: يزيد آخر مجموعة أرقام ويحفظ الأصفار الأولى. */
export function nextChequeNumber(last: string | undefined | null): string {
  const text = (last ?? "").trim();
  const match = /^(.*?)(\d+)(\D*)$/.exec(text);
  if (!match) return "";
  const chars = match[2].split("");
  let index = chars.length - 1;
  while (index >= 0) {
    if (chars[index] === "9") { chars[index] = "0"; index -= 1; } else { chars[index] = String(Number(chars[index]) + 1); break; }
  }
  const digits = index < 0 ? `1${chars.join("")}` : chars.join("");
  return `${match[1]}${digits}${match[3]}`;
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) message = body.message;
    } catch {
      message = response.status === 403 ? "ليست لديك صلاحية لهذه العملية." : fallback;
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as T;
}

export function createSupplierPaymentClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  const json = { ...headers, "Content-Type": "application/json" };
  const get = async <T,>(url: string, fallback: string) => readJson<T>(await fetch(url, { headers }), fallback);
  const post = async <T,>(url: string, body: unknown, fallback: string) =>
    readJson<T>(await fetch(url, { method: "POST", headers: json, body: JSON.stringify(body ?? {}) }), fallback);
  return {
    statement: (supplier: string) =>
      get<SupplierStatement>(`/api/purchases/payments/statement?supplier=${encodeURIComponent(supplier)}`, "تعذر تحميل كشف التاجر."),
    banks: () => get<{ banks: Bank[] }>("/api/purchases/payments/banks", "تعذر تحميل البنوك."),
    addBank: (name: string) => post<{ bankId: string; banks: Bank[] }>("/api/purchases/payments/banks", { name }, "تعذر إضافة البنك."),
    pay: (request: PayRequest) => post<PayResult>("/api/purchases/payments", request, "تعذر تسجيل الدفعة."),
    reverse: (paymentId: string, reason: string, date: string) =>
      post<{ paymentId: string; status: string; balance: number }>(
        `/api/purchases/payments/${encodeURIComponent(paymentId)}/reverse`,
        { reason, date },
        "تعذر إلغاء الدفعة.",
      ),
  };
}

export type SupplierPaymentClient = ReturnType<typeof createSupplierPaymentClient>;
