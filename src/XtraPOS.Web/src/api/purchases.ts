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
  /** لم يُشترَ الصنف بأي من وحداته قبلاً: «آخر تكلفة» من بطاقة الصنف. */
  lastFromItemCard?: boolean;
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
  /** «التكلفة قبل» بوحدة السطر: آخر تكلفة شراء للصنف قبل الفاتورة (بأي وحدة، محوّلة)، وإلا تكلفة بطاقة الصنف. */
  previousCost?: number | null;
  /** تكلفة الشركة بعد التثبيت بوحدة السطر. */
  costAfterLine?: number | null;
  companyQuantityBefore: number | null;
  ownerQuantity: number | null;
  item: PurchaseItemInfo | null;
  /** في الفاتورة الأصلية: ما أُرجع من هذا الصنف للتاجر في مرتجعات مربوطة بها (بوحدة السطر تقريباً، 0 إن لم يُرجع شيء). */
  returnedQuantity?: number | null;
  /** في سطر المرتجع (كمية سالبة): الفواتير المربوطة به. */
  returnLinks?: ReturnLink[] | null;
}

/** ربط سطر مرتجع بفاتورة دخل فيها الصنف: الكمية (موجبة) بوحدة السطر. */
export interface ReturnLink {
  sourceInvoiceId: string;
  sourceInvoiceNumber: number | null;
  sourceSupplierInvoiceNumber: string | null;
  sourceInvoiceDate: string | null;
  quantity: number;
  unitCost: number | null;
  amount?: number | null;
}

/** مرتجع مربوط بفاتورة أصلية (يظهر في الفاتورة الأصلية). */
export interface SourceReturn {
  invoiceId: string;
  invoiceNumber: number;
  status: PurchaseStatus;
  invoiceDate: string;
  amount: number;
  items: { itemId: string; itemNumber: string; itemName: string; quantity: number; amount: number | null }[];
}

/** فاتورة دخل فيها الصنف من نفس التاجر (لشاشة ربط المرتجع). الكميات بوحدة الصنف المطلوب. */
export interface ReturnSource {
  invoiceId: string;
  invoiceNumber: number;
  supplierInvoiceNumber: string | null;
  invoiceDate: string;
  legacy: boolean;
  quantity: number;
  returned: number;
  available: number;
  unitCost: number;
}

export interface ReturnSources {
  itemId: string;
  itemNumber: string;
  itemName: string;
  unitsPerItem: number;
  sources: ReturnSource[];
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
  /** أُدخلت على جهاز آخر (الموبايل مثلاً): للعرض هنا. */
  otherDevice?: boolean;
  /** أسطر المرتجع (كمية سالبة) في هذه الفاتورة. */
  returnLines?: number;
  /** عدد المرتجعات المربوطة بهذه الفاتورة. */
  returnCount?: number;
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
  /** أُدخلت على جهاز آخر (الموبايل مثلاً): تُعدَّل أو يُلغى تثبيتها من ذلك الجهاز. */
  otherDevice?: boolean;
  lines: PurchaseLine[];
  /** المرتجعات المربوطة بهذه الفاتورة (فاتورة أصلية). */
  returns?: SourceReturn[];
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
  /** lineTotal: الإجمالي كما كتبه المستخدم. غائب = الكمية × التكلفة. */
  lines: { itemId: string; quantity: number; unitCost: number; lineTotal?: number; links?: ReturnLinkRequest[] }[];
}

export interface ReturnLinkRequest {
  sourceInvoiceId: string;
  quantity: number;
  sourceInvoiceNumber?: number | null;
  sourceSupplierInvoiceNumber?: string | null;
  sourceInvoiceDate?: string | null;
  unitCost?: number | null;
}

export interface InvoiceFilters {
  from: string;
  to: string;
  supplier: string;
  status: "" | PurchaseStatus;
  search: string;
}

export type LedgerEntryType =
  | "Invoice"
  | "InvoiceReversal"
  | "Payment"
  | "PaymentReversal"
  | "OpeningBalance"
  | "Adjustment"
  | "Return"
  | "ReturnReversal";

export const LEDGER_TEXT: Record<LedgerEntryType, string> = {
  Invoice: "فاتورة",
  InvoiceReversal: "إلغاء تثبيت فاتورة",
  Payment: "دفعة شيك",
  PaymentReversal: "إلغاء دفعة",
  OpeningBalance: "رصيد افتتاحي",
  Adjustment: "تسوية",
  Return: "مرتجع",
  ReturnReversal: "إلغاء مرتجع",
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
  /** قيد مرتجع: فاتورة المرتجع (invoiceId/invoiceNumber = الفاتورة الأصلية التي خُصم منها). */
  returnInvoiceId?: string | null;
  returnInvoiceNumber?: number | null;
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
  /** الإجمالي كما كتبه المستخدم: يبقى ثابتاً وتُحسب منه التكلفة. غائب = التكلفة هي الثابتة ويُحسب منها الإجمالي. */
  total?: string;
  /** سطر مرتجع: الفواتير المربوطة والكمية من كل واحدة. */
  links?: ReturnLink[];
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

/** الإجمالي المكتوب رقماً، أو null إن كانت التكلفة هي الثابتة (أو لم يُكتب رقم صحيح). */
export function typedTotal(line: Pick<DraftLine, "total">): number | null {
  const total = line.total === undefined ? null : parseAmount(line.total);
  return total === null ? null : round4(total);
}

export function lineTotal(line: Pick<DraftLine, "quantity" | "unitCost" | "total">): number {
  const typed = typedTotal(line);
  if (typed !== null) return typed;
  const quantity = parseAmount(line.quantity) ?? 0;
  const cost = parseAmount(line.unitCost) ?? 0;
  return round4(quantity * cost);
}

/** تعديل الإجمالي يحسب التكلفة = الإجمالي ÷ الكمية (كما في النظام القديم). */
export function costFromTotal(quantity: string, total: string): string {
  const amount = parseAmount(quantity);
  const sum = parseAmount(total);
  if (amount === null || amount === 0 || sum === null) return "";
  return String(round4(sum / amount));
}

/** المستخدم كتب الإجمالي: يثبت كما كتبه وتتعدل التكلفة. */
export function withTotal(line: DraftLine, total: string): DraftLine {
  return { ...line, total, unitCost: costFromTotal(line.quantity, total) };
}

/** المستخدم كتب التكلفة: تثبت كما كتبها ويتعدل الإجمالي. */
export function withCost(line: DraftLine, unitCost: string): DraftLine {
  return { ...line, unitCost, total: undefined };
}

/** تغيير الكمية: آخر رقم كتبه المستخدم (الإجمالي أو التكلفة) يبقى ويُحسب الآخر. إشارة الإجمالي تتبع الكمية (مرتجع أو شراء). */
export function withQuantity(line: DraftLine, quantity: string): DraftLine {
  const typed = typedTotal(line);
  if (line.total === undefined || typed === null) return { ...line, quantity };
  const total = typed * (parseAmount(quantity) ?? 0) < 0 ? String(-typed) : line.total;
  return { ...line, quantity, total, unitCost: costFromTotal(quantity, total) };
}

export function invoiceTotal(lines: DraftLine[]): number {
  return round4(lines.reduce((sum, line) => sum + lineTotal(line), 0));
}

/**
 * أخطاء تمنع الحفظ: كمية صفر أو غير رقمية، أو تكلفة سالبة أو غير رقمية. الكمية السالبة مرتجع للتاجر.
 * التكلفة الفارغة أو صفر مسموحة في المسودة وممنوعة عند التثبيت.
 */
export function lineError(line: Pick<DraftLine, "quantity" | "unitCost">): string {
  const quantity = parseAmount(line.quantity);
  if (quantity === null) return "أدخل كمية صحيحة.";
  if (quantity === 0) return "الكمية لا يمكن أن تكون صفراً.";
  // التكلفة الفارغة تُحفظ صفراً في المسودة؛ التثبيت وحده يطلبها.
  if (!line.unitCost.trim()) return "";
  const cost = parseAmount(line.unitCost);
  if (cost === null || cost < 0) return "أدخل تكلفة صحيحة.";
  return "";
}

/** سطر مرتجع للتاجر: كمية سالبة. */
export function isReturnLine(line: Pick<DraftLine, "quantity">): boolean {
  const quantity = parseAmount(line.quantity);
  return quantity !== null && quantity < 0;
}

/** الكمية المربوطة من سطر المرتجع (موجبة). */
export function linkedQuantity(links: Pick<ReturnLink, "quantity">[] | undefined): number {
  return round4((links ?? []).reduce((sum, link) => sum + (Number(link.quantity) || 0), 0));
}

/** تحذير سطر المرتجع: لم يُربط بفواتير، أو رُبط بأقل/أكثر من كميته. */
export function returnLinkWarning(line: Pick<DraftLine, "quantity" | "links">): string {
  const quantity = parseAmount(line.quantity);
  if (quantity === null || quantity >= 0) return "";
  const needed = round4(-quantity);
  const linked = linkedQuantity(line.links);
  if (linked === 0) return "اضغط Enter على الكمية أو «الفواتير» لاختيار الفواتير التي دخل فيها الصنف.";
  if (linked < needed) return `رُبط ${linked} من ${needed}. أكمل الربط قبل التثبيت.`;
  if (linked > needed) return `المربوط ${linked} أكثر من كمية المرتجع ${needed}.`;
  return "";
}

/**
 * يوزّع كمية المرتجع على الفواتير المختارة بالترتيب المعروض (الأحدث أولاً)، ولا يتجاوز المتاح في كل واحدة.
 * يعيد الكمية لكل فاتورة مختارة (قد يبقى جزء غير موزّع إن لم يكفِ المتاح).
 */
export function allocateReturn(needed: number, sources: Pick<ReturnSource, "invoiceId" | "available">[], selected: string[]): Map<string, number> {
  const result = new Map<string, number>();
  let left = round4(Math.max(0, needed));
  for (const source of sources) {
    if (!selected.includes(source.invoiceId)) continue;
    const take = round4(Math.min(left, Math.max(0, source.available)));
    result.set(source.invoiceId, take);
    left = round4(left - take);
  }
  return result;
}

/** تكلفة المرتجع: متوسط تكلفة الفواتير المربوطة مرجّحاً بالكمية (هي ما يُخصم من التاجر). */
export function weightedReturnCost(links: Pick<ReturnLink, "quantity" | "unitCost">[]): number | null {
  let quantity = 0;
  let total = 0;
  for (const link of links) {
    if (!(link.quantity > 0) || link.unitCost == null) continue;
    quantity += link.quantity;
    total += link.quantity * link.unitCost;
  }
  return quantity > 0 ? round4(total / quantity) : null;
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
      // قيود المرتجع تُسجَّل على الفاتورة الأصلية ومعها رقم فاتورة المرتجع.
      else if (entry.returnInvoiceId === invoiceId) total -= entry.amount;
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
  const typedByItem = new Map(known.map((line) => [line.item.itemId, line.total]));
  /** الإجمالي المكتوب يبقى ثابتاً بعد الحفظ، وكذلك المحفوظ الذي لا يساوي الكمية × التكلفة المقرّبة (150 لا 149.9999). */
  const savedTotal = (line: PurchaseLine): string | undefined => {
    if (line.lineTotal == null) return undefined;
    const typed = typedByItem.get(line.itemId);
    if (typed !== undefined && typedTotal({ total: typed }) === line.lineTotal) return typed;
    return line.lineTotal === round4(line.quantity * line.unitCost) ? undefined : String(line.lineTotal);
  };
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
    total: savedTotal(line),
    ...(line.quantity < 0 ? { links: (line.returnLinks ?? []).map((link) => ({ ...link })) } : {}),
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
    returnSources: (supplier: string, itemId: string, exclude: string | null) => {
      const params = new URLSearchParams({ supplier, itemId });
      if (exclude) params.set("exclude", exclude);
      return get<ReturnSources>(`/api/purchases/returns/sources?${params}`, "تعذر تحميل فواتير الصنف.");
    },
    items: (search: string) =>
      get<{ items: PurchaseItemInfo[] }>(`/api/purchases/items?search=${encodeURIComponent(search)}`, "تعذر البحث عن الصنف."),
    retryCentral: () =>
      send<{ sent: number; remaining: number; error: string | null }>("/api/purchases/central/retry", {}, "تعذر الإرسال إلى المركز."),
  };
}

export type PurchaseClient = ReturnType<typeof createPurchaseClient>;

/** فلاتر عرض «رصيد التاجر». تُطبَّق على القيود المحمّلة؛ الرصيد يبقى رصيد الدفتر كاملاً. */
export type LedgerKind = "" | "invoices" | "returns" | "payments" | "opening";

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
  returns: ["Return", "ReturnReversal"],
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
 * وقيود المرتجع مسجّلة على الفاتورة الأصلية، فتظهر معها مرتجعاتها؛ ورقم فاتورة المرتجع يُظهر فواتيرها الأصلية ودفعاتها.
 */
export function filterLedger(entries: LedgerEntry[], filters: LedgerFilters): LedgerEntry[] {
  const invoice = latinNumber(filters.invoice);
  const cheque = latinNumber(filters.cheque ?? "").replace(/\s+/g, "");
  const types = filters.kind ? LEDGER_KIND_TYPES[filters.kind] : null;
  // رقم فاتورة مرتجع: تُضاف الفواتير الأصلية التي خُصم منها، فتظهر مع مرتجعاتها ودفعاتها.
  const related = new Set<number>();
  if (invoice) {
    for (const entry of entries) {
      if (entry.invoiceNumber === null) continue;
      if (entry.returnInvoiceNumber != null && String(entry.returnInvoiceNumber) === invoice) related.add(entry.invoiceNumber);
    }
  }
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
      // قيد المرتجع يحمل الفاتورة الأصلية ورقم فاتورة المرتجع: يظهر عند فلترة أيٍّ منهما.
      const own =
        invoiceMatches(invoice, entry.invoiceNumber, entry.supplierInvoiceNumber) ||
        (entry.invoiceNumber !== null && related.has(entry.invoiceNumber)) ||
        (entry.returnInvoiceNumber != null && String(entry.returnInvoiceNumber) === invoice);
      const covered =
        entry.payment?.invoices.some(
          (line) => invoiceMatches(invoice, line.invoiceNumber, line.supplierInvoiceNumber) || (line.invoiceNumber !== null && related.has(line.invoiceNumber)),
        ) ?? false;
      if (!own && !covered) return false;
    }
    return true;
  });
}
