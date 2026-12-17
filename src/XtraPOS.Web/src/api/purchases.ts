import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

export type PurchaseStatus = "Draft" | "Approved";
export type PaymentMethod = "Cash" | "Credit" | "Cheque";

export const PAYMENT_TEXT: Record<PaymentMethod, string> = {
  Credit: "آجل",
  Cash: "نقداً",
  Cheque: "شيك",
};

export const STATUS_TEXT: Record<PurchaseStatus, string> = {
  Draft: "غير مثبّتة",
  Approved: "مثبّتة",
};

/** معلومات الصنف الحية في هذا الفرع: الوحدة الداخلية، التكلفة والكمية، سعر البيع، آخر شراء. */
export interface PurchaseItemInfo {
  itemId: string;
  itemNumber: string;
  itemName: string;
  valid: boolean;
  ownerItemId: string | null;
  ownerItemNumber: string;
  ownerItemName: string;
  unitsPerItem: number;
  currentCost: number | null;
  onHand: number | null;
  ownerOnHand: number | null;
  companyOnHand?: number | null;
  fromCentral?: boolean;
  salePrice: number | null;
  lastCost: number | null;
  lastSupplier: string | null;
  lastDate: string | null;
}

export interface PurchaseLine {
  lineId: string;
  lineNo: number;
  itemId: string;
  itemNumber: string;
  itemName: string;
  quantity: number;
  unitCost: number;
  lineTotal: number;
  costBefore: number | null;
  costAfter: number | null;
  companyQuantityBefore: number | null;
  ownerQuantity: number | null;
  item: PurchaseItemInfo | null;
}

export interface PurchaseInvoiceSummary {
  invoiceId: string;
  invoiceNumber: number;
  supplierName: string;
  supplierInvoiceNumber: string | null;
  paymentMethod: PaymentMethod;
  invoiceDate: string;
  status: PurchaseStatus;
  totalCost: number;
  lineCount: number;
  createdByName: string | null;
  createdAt: string;
  approvedByName: string | null;
  approvedAt: string | null;
  notes: string | null;
  centralPending: number;
  centralError: string | null;
  /** مستوردة من النظام القديم: للعرض فقط. */
  legacy?: boolean;
}

export interface PurchaseInvoice {
  invoiceId: string;
  invoiceNumber: number;
  localNumber?: number;
  supplierName: string;
  supplierInvoiceNumber: string | null;
  paymentMethod: PaymentMethod;
  invoiceDate: string;
  notes: string | null;
  status: PurchaseStatus;
  totalCost: number;
  approvalRound: number;
  createdByName: string | null;
  createdAt: string | null;
  approvedByName: string | null;
  approvedAt: string | null;
  unapprovedByName: string | null;
  unapprovedAt: string | null;
  centralPending: number;
  centralError: string | null;
  /** مستوردة من النظام القديم: لم ترحّل مخزوناً ولا تكلفة، ولا يُلغى تثبيتها ولا تُحذف ولا تُحوَّل. */
  legacy?: boolean;
  lines: PurchaseLine[];
}

/** ما يُحفظ على هذا الجهاز من فاتورة لم تصل الخادم بعد (الحفظ التلقائي). */
export interface PurchaseDraftBackup {
  invoiceId: string | null;
  invoiceNumber: number | null;
  supplier: string;
  supplierInvoice: string;
  payment: PaymentMethod;
  date: string;
  notes: string;
  lines: DraftLine[];
}

export interface SaveInvoiceRequest {
  invoiceId?: string | null;
  supplierName: string;
  supplierInvoiceNumber: string;
  paymentMethod: PaymentMethod;
  invoiceDate: string;
  notes: string;
  lines: { itemId: string; quantity: number; unitCost: number }[];
}

export interface InvoiceFilters {
  from: string;
  to: string;
  supplier: string;
  status: "" | PurchaseStatus;
  search: string;
}

export type LedgerEntryType = "Invoice" | "InvoiceReversal" | "Payment" | "PaymentReversal" | "OpeningBalance" | "Adjustment";

export const LEDGER_TEXT: Record<LedgerEntryType, string> = {
  Invoice: "فاتورة",
  InvoiceReversal: "إلغاء تثبيت فاتورة",
  Payment: "دفعة شيك",
  PaymentReversal: "إلغاء دفعة",
  OpeningBalance: "رصيد افتتاحي",
  Adjustment: "تسوية",
};

/** طريقة دفعة التاجر: الشيك، ومن النظام القديم النقدي والمسبق (من سحب درج). */
export const SUPPLIER_PAYMENT_METHOD_TEXT: Record<string, string> = {
  Cheque: "شيك",
  Cash: "نقداً",
  ExternalCheque: "شيك خارجي",
  Prepaid: "مسبق من الدرج",
};

/** عنوان قيد الدفتر: «دفعة شيك» أو «دفعة نقداً»…، والباقي حسب نوعه. */
export function ledgerEntryText(entryType: LedgerEntryType, method: string | null | undefined): string {
  if (entryType === "Payment" && method && method !== "Cheque") return `دفعة ${SUPPLIER_PAYMENT_METHOD_TEXT[method] ?? method}`;
  return LEDGER_TEXT[entryType] ?? entryType;
}

export interface LedgerEntry {
  entryId: string;
  entryType: LedgerEntryType;
  amount: number;
  balance: number;
  invoiceId: string | null;
  invoiceNumber: number | null;
  supplierInvoiceNumber: string | null;
  paymentMethod: PaymentMethod | null;
  entryDate: string;
  createdByName: string | null;
  createdAt: string;
  branchName: string | null;
  /** ملاحظة القيد (تسويات النظام القديم). */
  notes?: string | null;
  /** تفاصيل الدفعة لقيدَي الدفعة وإلغائها، وإلا null (أو غائب من مركز قديم). */
  payment?: LedgerPayment | null;
}

/** فاتورة غطّتها الدفعة والمبلغ المخصَّص لها. */
export interface LedgerPaymentInvoice {
  invoiceId: string;
  invoiceNumber: number | null;
  supplierInvoiceNumber: string | null;
  amount: number;
}

export interface LedgerPayment {
  paymentId: string;
  method: string;
  bankName: string | null;
  chequeNumber: string | null;
  dueDate: string | null;
  receiverName: string | null;
  status: "Active" | "Reversed";
  reverseReason: string | null;
  /** تفاصيل دفعة النظام القديم (الفواتير المغطاة، النقطة، التدقيق). */
  notes?: string | null;
  /** مصدر الشيك الخارجي. */
  chequeSource?: string | null;
  /** للدفعة صورة (شيك مصوَّر). */
  hasImage?: boolean;
  amount?: number;
  paymentDate?: string;
  createdByName?: string | null;
  createdAt?: string;
  reversedByName?: string | null;
  reversedAt?: string | null;
  invoices: LedgerPaymentInvoice[];
}

export interface SupplierBalance {
  supplierName: string;
  balance: number;
  pendingTotal: number;
  entries: LedgerEntry[];
  pending: { invoiceId: string; invoiceNumber: number; amount: number; entryDate: string; createdAt: string; error: string | null }[];
}

/** سطر في نموذج الإدخال قبل الحفظ: الكمية والتكلفة نصوص كما كتبها المستخدم. */
export interface DraftLine {
  key: string;
  item: PurchaseItemInfo;
  quantity: string;
  unitCost: string;
}

export function parseAmount(value: string): number | null {
  const normalized = value
    .trim()
    .replace(/[٠-٩]/g, (digit) => String("٠١٢٣٤٥٦٧٨٩".indexOf(digit)))
    .replace(/[۰-۹]/g, (digit) => String("۰۱۲۳۴۵۶۷۸۹".indexOf(digit)))
    .replace(/[٫,]/g, ".");
  if (!normalized || !/^-?\d*(\.\d*)?$/.test(normalized) || normalized === "." || normalized === "-") return null;
  const parsed = Number(normalized);
  return Number.isFinite(parsed) ? parsed : null;
}

export function round4(value: number): number {
  return Math.round((value + Number.EPSILON) * 10000) / 10000;
}

export function lineTotal(line: Pick<DraftLine, "quantity" | "unitCost">): number {
  const quantity = parseAmount(line.quantity) ?? 0;
  const cost = parseAmount(line.unitCost) ?? 0;
  return round4(quantity * cost);
}

/** تعديل الإجمالي يحسب التكلفة = الإجمالي ÷ الكمية (كما في النظام القديم). */
export function costFromTotal(quantity: string, total: string): string {
  const amount = parseAmount(quantity);
  const sum = parseAmount(total);
  if (amount === null || amount <= 0 || sum === null) return "";
  return String(round4(sum / amount));
}

export function invoiceTotal(lines: DraftLine[]): number {
  return round4(lines.reduce((sum, line) => sum + lineTotal(line), 0));
}

/** أخطاء تمنع الحفظ: كمية غير موجبة أو تكلفة سالبة أو غير رقمية. التكلفة الفارغة أو صفر مسموحة في المسودة وممنوعة عند التثبيت. */
export function lineError(line: Pick<DraftLine, "quantity" | "unitCost">): string {
  const quantity = parseAmount(line.quantity);
  if (quantity === null || quantity <= 0) return "الكمية يجب أن تكون أكبر من صفر.";
  // التكلفة الفارغة تُحفظ صفراً في المسودة؛ التثبيت وحده يطلبها.
  if (!line.unitCost.trim()) return "";
  const cost = parseAmount(line.unitCost);
  if (cost === null || cost < 0) return "أدخل تكلفة صحيحة.";
  return "";
}

/** تحذير فقط: سعر البيع الأساسي أقل من تكلفة الشراء (كما في النظام القديم). */
export function priceWarning(line: DraftLine): string {
  const cost = parseAmount(line.unitCost);
  if (cost === null || cost <= 0 || line.item.salePrice == null) return "";
  return line.item.salePrice < cost ? "سعر البيع أقل من التكلفة." : "";
}

/** التاجر كما يكتبه المستخدم يُطابَق مع السجل بلا فرق الهمزات والتاء المربوطة والمسافات. */
export function supplierKey(name: string): string {
  return name
    .trim()
    .replace(/\s+/g, " ")
    .replace(/[ً-ٰٟـ]/g, "")
    .replace(/[أإآٱ]/g, "ا")
    .replace(/[ىی]/g, "ي")
    .replace(/ک/g, "ك")
    .split(" ")
    .map((word) => word.replace(/[ةه]$/, "ه"))
    .join(" ")
    .toUpperCase();
}

export function matchSuppliers(suppliers: string[], text: string, limit = 8): string[] {
  const key = supplierKey(text);
  if (!key) return suppliers.slice(0, limit);
  return suppliers.filter((name) => supplierKey(name).includes(key)).slice(0, limit);
}

export function exactSupplier(suppliers: string[], text: string): string | null {
  const key = supplierKey(text);
  return key ? suppliers.find((name) => supplierKey(name) === key) ?? null : null;
}

/**
 * رصيد التاجر قبل هذه الفاتورة: رصيد الدفتر مع ما لم يصل المركز بعد من هذا الجهاز،
 * بعد طرح أثر الفاتورة نفسها (تثبيتها وإلغاء تثبيتها) إن كانت مثبّتة سابقاً.
 */
export function balanceBefore(data: Pick<SupplierBalance, "balance" | "pendingTotal" | "entries" | "pending">, invoiceId: string | null): number {
  const entries = Array.isArray(data.entries) ? data.entries : [];
  const pending = Array.isArray(data.pending) ? data.pending : [];
  let total = (Number(data.balance) || 0) + (Number(data.pendingTotal) || 0);
  if (invoiceId) {
    for (const entry of entries) {
      if (entry.invoiceId === invoiceId && (entry.entryType === "Invoice" || entry.entryType === "InvoiceReversal")) total -= entry.amount;
    }
    for (const row of pending) if (row.invoiceId === invoiceId) total -= row.amount;
  }
  return round4(total);
}

/**
 * أسطر النموذج من الفاتورة. known: أسطر النموذج قبل الرد، فمعلومات الصنف تبقى كما كانت حين لا يحملها الرد
 * (رد التثبيت من قاعدة هذا الجهاز قد لا يعرف صنفاً لم يصله بعد).
 */
export function toDraftLines(invoice: PurchaseInvoice, known: DraftLine[] = []): DraftLine[] {
  const byItem = new Map(known.map((line) => [line.item.itemId, line.item]));
  return invoice.lines.map((line) => ({
    key: line.lineId,
    item: line.item ?? byItem.get(line.itemId) ?? {
      itemId: line.itemId,
      itemNumber: line.itemNumber,
      itemName: line.itemName,
      valid: true,
      ownerItemId: null,
      ownerItemNumber: line.itemNumber,
      ownerItemName: line.itemName,
      unitsPerItem: 1,
      currentCost: null,
      onHand: null,
      ownerOnHand: null,
      salePrice: null,
      lastCost: null,
      lastSupplier: null,
      lastDate: null,
    },
    quantity: String(line.quantity),
    unitCost: String(line.unitCost),
  }));
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) message = body.message;
    } catch {
      message = response.status === 403 ? "ليست لديك صلاحية للفواتير والتجار." : fallback;
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as T;
}

export function createPurchaseClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  const json = { ...headers, "Content-Type": "application/json" };
  const get = async <T,>(url: string, fallback: string) => readJson<T>(await fetch(url, { headers }), fallback);
  const send = async <T,>(url: string, body: unknown, fallback: string, method = "POST") =>
    readJson<T>(await fetch(url, { method, headers: json, body: JSON.stringify(body ?? {}) }), fallback);
  return {
    list: (filters: InvoiceFilters) => {
      const params = new URLSearchParams();
      if (filters.from) params.set("from", filters.from);
      if (filters.to) params.set("to", filters.to);
      if (filters.supplier.trim()) params.set("supplier", filters.supplier.trim());
      if (filters.status) params.set("status", filters.status);
      if (filters.search.trim()) params.set("search", filters.search.trim());
      return get<{ invoices: PurchaseInvoiceSummary[] }>(`/api/purchases/invoices?${params}`, "تعذر تحميل الفواتير.");
    },
    create: () => send<PurchaseInvoice>("/api/purchases/invoices/new", {}, "تعذر فتح فاتورة جديدة."),
    get: (invoiceId: string) => get<PurchaseInvoice>(`/api/purchases/invoices/${encodeURIComponent(invoiceId)}`, "تعذر تحميل الفاتورة."),
    /** quick: الحفظ التلقائي. الرد بلا معلومات الأصناف (item = null)، فلا يُستعمل لملء الأسطر. */
    save: (request: SaveInvoiceRequest, options: { quick?: boolean } = {}) =>
      send<PurchaseInvoice>(options.quick ? "/api/purchases/invoices?quick=true" : "/api/purchases/invoices", request, "تعذر حفظ الفاتورة."),
    remove: (invoiceId: string) =>
      send<{ deleted: boolean }>(`/api/purchases/invoices/${encodeURIComponent(invoiceId)}`, {}, "تعذر حذف الفاتورة.", "DELETE"),
    approve: (invoiceId: string) =>
      send<PurchaseInvoice>(`/api/purchases/invoices/${encodeURIComponent(invoiceId)}/approve`, {}, "تعذر تثبيت الفاتورة."),
    unapprove: (invoiceId: string) =>
      send<PurchaseInvoice>(`/api/purchases/invoices/${encodeURIComponent(invoiceId)}/unapprove`, {}, "تعذر إلغاء تثبيت الفاتورة."),
    suppliers: () => get<{ centralAvailable: boolean; suppliers: string[] }>("/api/purchases/suppliers", "تعذر تحميل التجار."),
    balance: (name: string) =>
      get<SupplierBalance>(`/api/purchases/suppliers/balance?name=${encodeURIComponent(name)}`, "تعذر تحميل رصيد التاجر."),
    items: (search: string) =>
      get<{ items: PurchaseItemInfo[] }>(`/api/purchases/items?search=${encodeURIComponent(search)}`, "تعذر البحث عن الصنف."),
    retryCentral: () =>
      send<{ sent: number; remaining: number; error: string | null }>("/api/purchases/central/retry", {}, "تعذر الإرسال إلى المركز."),
  };
}

export type PurchaseClient = ReturnType<typeof createPurchaseClient>;

/** فلاتر عرض «رصيد التاجر». تُطبَّق على القيود المحمّلة؛ الرصيد يبقى رصيد الدفتر كاملاً. */
export type LedgerKind = "" | "invoices" | "payments" | "opening";

/** طريقة الدفعة في الفلتر: نقدي (ومعه «مسبق من الدرج» القديم)، شيكات، شيكات خارجية. */
export type LedgerMethod = "" | "Cash" | "Cheque" | "ExternalCheque";

export interface LedgerFilters {
  from: string;
  to: string;
  kind: LedgerKind;
  invoice: string;
  /** يحصر العرض بالدفعات (وإلغائها) بهذه الطريقة. */
  method?: LedgerMethod;
  /** رقم الشيك: فارغ = كل الشيكات، وإلا الشيك نفسه. */
  cheque?: string;
}

export const EMPTY_LEDGER_FILTERS: LedgerFilters = { from: "", to: "", kind: "", invoice: "", method: "", cheque: "" };

const LEDGER_KIND_TYPES: Record<Exclude<LedgerKind, "">, LedgerEntryType[]> = {
  invoices: ["Invoice", "InvoiceReversal"],
  payments: ["Payment", "PaymentReversal"],
  opening: ["OpeningBalance"],
};

export function ledgerFiltersActive(filters: LedgerFilters): boolean {
  return Boolean(filters.from || filters.to || filters.kind || filters.invoice.trim() || filters.method || (filters.cheque ?? "").trim());
}

function latinNumber(text: string): string {
  return text.trim().replace(/[٠-٩]/g, (digit) => String(digit.charCodeAt(0) - 0x0660));
}

function invoiceMatches(invoice: string, ours: number | null, theirs: string | null): boolean {
  return (ours !== null && String(ours) === invoice) || latinNumber(theirs ?? "") === invoice;
}

/**
 * يُبقي القيود المطابقة: التاريخ بين من وإلى (شاملاً)، نوع القيد، ورقم فاتورتنا أو رقم فاتورة التاجر مطابقاً تماماً.
 * قيد الدفعة (وإلغاؤها) يطابق رقم الفاتورة إن كانت من الفواتير التي غطّتها، فتظهر الفاتورة مع دفعاتها كما في النظام القديم.
 */
export function filterLedger(entries: LedgerEntry[], filters: LedgerFilters): LedgerEntry[] {
  const invoice = latinNumber(filters.invoice);
  const cheque = latinNumber(filters.cheque ?? "").replace(/\s+/g, "");
  const types = filters.kind ? LEDGER_KIND_TYPES[filters.kind] : null;
  return entries.filter((entry) => {
    const day = entry.entryDate.slice(0, 10);
    if (filters.from && day < filters.from) return false;
    if (filters.to && day > filters.to) return false;
    if (types && !types.includes(entry.entryType)) return false;
    if (filters.method) {
      const method = entry.payment?.method;
      if (!method) return false;
      const matches = filters.method === "Cash" ? method === "Cash" || method === "Prepaid" : method === filters.method;
      if (!matches) return false;
    }
    if (cheque) {
      const number = latinNumber(entry.payment?.chequeNumber ?? "").replace(/\s+/g, "");
      if (!number || number !== cheque) return false;
    }
    if (invoice) {
      const own = invoiceMatches(invoice, entry.invoiceNumber, entry.supplierInvoiceNumber);
      const covered = entry.payment?.invoices.some((line) => invoiceMatches(invoice, line.invoiceNumber, line.supplierInvoiceNumber)) ?? false;
      if (!own && !covered) return false;
    }
    return true;
  });
}
