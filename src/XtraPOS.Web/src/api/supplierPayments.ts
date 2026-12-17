import type { CashTransferView } from "../components/CashTransferDialogs";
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

export interface ChequeBook {
  firstNumber: number;
  lastNumber: number;
}

export interface Bank {
  bankId: string;
  name: string;
  lastChequeNumber?: string;
  nextChequeNumber?: string;
  /** دفاتر الشيكات المسجّلة للبنك (من رقم إلى رقم). */
  books?: ChequeBook[];
}

/** طريقة دفع التاجر في الشاشة. */
export type PaymentMethodChoice = "Cash" | "Cheque" | "ExternalCheque";

export const PAYMENT_METHOD_CHOICES: { value: PaymentMethodChoice; label: string }[] = [
  { value: "Cash", label: "نقدي" },
  { value: "Cheque", label: "شيك" },
  { value: "ExternalCheque", label: "شيك خارجي" },
];

const METHOD_KEY = "xtrapos.supplierPayment.method";

/** آخر طريقة اختيرت على هذا الجهاز تبقى الافتراضية (طلب المالك). */
export function readDefaultMethod(): PaymentMethodChoice {
  try {
    const saved = window.localStorage.getItem(METHOD_KEY);
    if (saved === "Cash" || saved === "Cheque" || saved === "ExternalCheque") return saved;
  } catch {
    // التخزين غير متاح.
  }
  return "Cheque";
}

export function saveDefaultMethod(method: PaymentMethodChoice): void {
  try {
    window.localStorage.setItem(METHOD_KEY, method);
  } catch {
    // التخزين غير متاح.
  }
}

/** هل الرقم داخل أحد دفاتر البنك؟ الرقم أرقام فقط (عربية أو لاتينية). */
export function chequeInBooks(cheque: string, books: ChequeBook[] | undefined): boolean {
  const text = cheque.replace(/\s+/g, "").replace(/[٠-٩]/g, (digit) => String(digit.charCodeAt(0) - 0x0660));
  if (!/^\d{1,15}$/.test(text)) return false;
  const value = Number(text);
  return (books ?? []).some((book) => value >= book.firstNumber && value <= book.lastNumber);
}

/** خطأ من الخادم مع رمزه (مثلاً cheque-book-missing). */
export class SupplierPaymentError extends SetupClientError {
  readonly code?: string;

  constructor(message: string, code?: string) {
    super(message);
    this.code = code;
  }
}

export const BOOK_MISSING = "cheque-book-missing";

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
  /** Cheque / Cash / ExternalCheque، وPrepaid لدفعات النظام القديم. */
  method?: string;
  /** مصدر الشيك الخارجي. */
  chequeSource?: string;
  hasImage?: boolean;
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
  method: PaymentMethodChoice;
  bankId?: string;
  chequeNumber?: string;
  externalBankName?: string;
  chequeSource?: string;
  /** نقدي: «حوالة من نقطة» تُستلم ثم تُدفع للتاجر. */
  cashTransferId?: string;
  paymentDate: string;
  dueDate?: string;
  amount: number;
  receiverName: string;
  allowOnAccount: boolean;
  allocations: { invoiceId: string; amount: number }[];
}

export interface PayResult {
  paymentId: string;
  replay: boolean;
  method?: string;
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
    let code: string | undefined;
    try {
      const body = (await response.json()) as { message?: string; code?: string };
      if (body.message?.trim()) message = body.message;
      code = body.code;
    } catch {
      message = response.status === 403 ? "ليست لديك صلاحية لهذه العملية." : fallback;
    }
    throw new SupplierPaymentError(message, code);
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
    addBank: (name: string, firstNumber?: number, lastNumber?: number) =>
      post<{ bankId: string; banks: Bank[] }>("/api/purchases/payments/banks", { name, firstNumber, lastNumber }, "تعذر إضافة البنك."),
    addBook: (bankId: string, firstNumber: number, lastNumber: number) =>
      post<{ bankId: string; banks: Bank[] }>(
        `/api/purchases/payments/banks/${encodeURIComponent(bankId)}/books`,
        { firstNumber, lastNumber },
        "تعذر إدخال دفتر الشيكات.",
      ),
    pay: (request: PayRequest) => post<PayResult>("/api/purchases/payments", request, "تعذر تسجيل الدفعة."),
    /** التحويلات الواردة لهذه النقطة (لـ«حوالة من نقطة»). */
    incomingTransfers: async () =>
      (await get<{ incoming?: CashTransferView[] }>("/api/cash-transfers", "تعذر تحميل الحوالات الواردة.")).incoming ?? [],
    uploadImage: (paymentId: string, image: { contentType: string; data: string }) =>
      post<{ paymentId: string; hasImage: boolean }>(
        `/api/purchases/payments/${encodeURIComponent(paymentId)}/image`,
        image,
        "تعذر حفظ الصورة.",
      ),
    /** صورة الدفعة كرابط blob للعرض. */
    imageUrl: async (paymentId: string) => {
      const response = await fetch(`/api/purchases/payments/${encodeURIComponent(paymentId)}/image`, { headers });
      if (!response.ok) await readJson(response, "لا توجد صورة لهذه الدفعة.");
      return URL.createObjectURL(await response.blob());
    },
    reverse: (paymentId: string, reason: string, date: string) =>
      post<{ paymentId: string; status: string; balance: number; drawerWarning?: string | null }>(
        `/api/purchases/payments/${encodeURIComponent(paymentId)}/reverse`,
        { reason, date },
        "تعذر إلغاء الدفعة.",
      ),
  };
}

export type SupplierPaymentClient = ReturnType<typeof createSupplierPaymentClient>;
