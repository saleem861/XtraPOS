import { ArrowLeftRight, Banknote, CheckCheck, CircleCheck, CirclePlus, Eye, Package, Pencil, Plus, Printer, ReceiptText, RefreshCw, RotateCcw, Save, Scale, Search, Trash2, Wallet, X } from "lucide-react";
import { FloatingFilters } from "./FloatingFilters";
import { ScanWrap } from "./ScanButton";
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from "react";
import {
  balanceBefore,
  createPurchaseClient,
  exactSupplier,
  invoiceTotal,
  isReturnLine,
  lineError,
  linkedQuantity,
  returnLinkWarning,
  lineTotal,
  parseAmount,
  PAYMENT_TEXT,
  priceWarning,
  round4,
  STATUS_TEXT,
  SUPPLIER_PAYMENT_METHOD_TEXT,
  toDraftLines,
  typedTotal,
  withCost,
  withQuantity,
  withTotal,
  type DraftLine,
  type InvoiceFilters,
  type PaymentMethod,
  type PurchaseClient,
  type PurchaseInvoice,
  type PurchaseInvoiceSummary,
  type PurchaseDraftBackup,
  type PurchaseItemInfo,
  type ReturnLink,
  type SaveInvoiceRequest,
  type SupplierBalance,
  EMPTY_LEDGER_FILTERS,
  filterLedger,
  ledgerEntryText,
  ledgerFiltersActive,
  type LedgerFilters,
  type LedgerKind,
  type LedgerEntry,
  type LedgerEntryType,
  type LedgerMethod,
  type LedgerPayment,
} from "../api/purchases";
import { createItemClient } from "../api/items";
import { createSupplierPaymentClient, type SupplierPaymentClient } from "../api/supplierPayments";
import { createItemCreateClient } from "../api/itemCreate";
import { isPhoneUi } from "../centralHost/mobile";
import { formatDate, formatDateTime, periodText } from "../dateFormat";
import { openPrintHtml } from "../inventory/followUpPrint";
import { buildPurchaseInvoiceHtml } from "../inventory/purchaseInvoicePrint";
import {
  AUTOSAVE_RETRY_MS,
  autosaveText,
  clearDraftBackup,
  PURCHASE_BACKUP_KEY,
  readDraftBackup,
  useAutosaveTimer,
  useSerialQueue,
  writeDraftBackup,
  type AutosaveState,
  type DraftBackup,
} from "../inventory/draftAutosave";
import type { DeviceSession } from "../types/setup";
import { DateInput } from "./DateInput";
import { FullKeyboard, writeFocused } from "./FullKeyboard";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { ItemCatalogScreen } from "./ItemCatalogScreen";
import { PosPadCard } from "./PosNumberPad";
import { PurchaseItemSearch } from "./PurchaseItemSearch";
import { ReturnSourcesDialog } from "./ReturnSourcesDialog";
import { ScreenHeader } from "./ScreenHeader";
import { SupplierField } from "./SupplierField";
import type { RegisterFilters } from "../api/paymentRegister";
import { PaymentRegisterScreen } from "./PaymentRegisterScreen";
import { SupplierPaymentsScreen } from "./SupplierPaymentsScreen";
import { ChequeImageButton, PaymentImage } from "./ChequeImage";
import { Waiting } from "./Waiting";
import "./purchases.css";
import { inBackground } from "./waitingActivity";

type View = { kind: "menu" } | { kind: "edit"; invoiceId: string | null; back: View; nonce?: number; restore?: PurchaseDraftBackup } | { kind: "browse" } | { kind: "balance"; supplier: string } | { kind: "payments"; supplier?: string; back?: View } | { kind: "register"; filters?: RegisterFilters };

const money = (value: number | null | undefined) =>
  value === null || value === undefined ? "—" : value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 });
const qty = (value: number | null | undefined) =>
  value === null || value === undefined ? "—" : value.toLocaleString("en-US", { maximumFractionDigits: 4 });

function today(): string {
  const now = new Date();
  const month = String(now.getMonth() + 1).padStart(2, "0");
  const day = String(now.getDate()).padStart(2, "0");
  return `${now.getFullYear()}-${month}-${day}`;
}

function monthStart(): string {
  return `${today().slice(0, 8)}01`;
}

/** وقت إدخال الفاتورة HH:mm (24 ساعة) بتوقيت الجهاز. */
function timeOf(value: string | null | undefined): string {
  if (!value) return "—";
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "—";
  return `${String(date.getHours()).padStart(2, "0")}:${String(date.getMinutes()).padStart(2, "0")}`;
}

function message(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback;
}

/** «الفواتير والتجار»: إضافة فاتورة شراء، واستعراض الفواتير، ورصيد التاجر. */
/** البطاقة الداخلية التي تُفتح مباشرة (من «اختصارات» الرئيسية). */
export type PurchasesStart = "menu" | "new" | "browse" | "balance" | "payments" | "register";

function startView(start: PurchasesStart): View {
  switch (start) {
    case "new": return { kind: "edit", invoiceId: null, back: { kind: "menu" }, nonce: Date.now() };
    case "browse": return { kind: "browse" };
    case "balance": return { kind: "balance", supplier: "" };
    case "payments": return { kind: "payments" };
    case "register": return { kind: "register" };
    default: return { kind: "menu" };
  }
}

export function PurchasesScreen({ session, userName = "", canReversePayment = false, start = "menu", onBack }: { session: DeviceSession; userName?: string; canReversePayment?: boolean; start?: PurchasesStart; onBack: () => void }) {
  const client = useMemo(() => createPurchaseClient(session), [session]);
  const [view, setView] = useState<View>(() => startView(start));
  const [suppliers, setSuppliers] = useState<string[]>([]);
  // نسخة على هذا الجهاز من فاتورة لم يكتمل حفظها (انقطاع كهرباء أو مركز غير متاح): تُعرض للاستعادة.
  const [backup, setBackup] = useState<DraftBackup<PurchaseDraftBackup> | null>(() => readDraftBackup<PurchaseDraftBackup>(PURCHASE_BACKUP_KEY));
  useEffect(() => {
    if (view.kind === "menu") setBackup(readDraftBackup<PurchaseDraftBackup>(PURCHASE_BACKUP_KEY));
  }, [view]);

  const loadSuppliers = useCallback(async () => {
    try {
      const result = await inBackground(() => client.suppliers());
      setSuppliers(result.suppliers);
    } catch {
      setSuppliers([]);
    }
  }, [client]);

  useEffect(() => {
    void loadSuppliers();
  }, [loadSuppliers]);

  if (view.kind === "edit") {
    return (
      <InvoiceEditor
        key={view.invoiceId ?? `new-${view.nonce}`}
        client={client}
        session={session}
        userName={userName}
        invoiceId={view.invoiceId}
        restore={view.restore ?? null}
        suppliers={suppliers}
        onSaved={() => void loadSuppliers()}
        onSupplierBalance={(supplier) => setView({ kind: "balance", supplier })}
        onSupplierPayment={(supplier, savedId) => setView({
          kind: "payments",
          supplier,
          // الرجوع من شاشة الدفع يعيد إلى الفاتورة نفسها (بعد حفظها).
          back: savedId ? { kind: "edit", invoiceId: savedId, back: view.back } : view.back,
        })}
        onNew={() => setView({ kind: "edit", invoiceId: null, back: view.back, nonce: Date.now() })}
        onOpenInvoice={(other) => setView({ kind: "edit", invoiceId: other, back: view })}
        onBack={() => setView(view.back)}
      />
    );
  }

  if (view.kind === "browse") {
    return (
      <InvoiceBrowser
        client={client}
        suppliers={suppliers}
        onOpen={(invoiceId) => setView({ kind: "edit", invoiceId, back: view })}
        onBack={() => setView({ kind: "menu" })}
      />
    );
  }

  if (view.kind === "payments") {
    return (
      <SupplierPaymentsScreen
        session={session}
        suppliers={suppliers}
        canReverse={canReversePayment}
        initialSupplier={view.supplier}
        onOpenBalance={(supplier) => setView({ kind: "balance", supplier })}
        onBack={() => setView(view.back ?? { kind: "menu" })}
      />
    );
  }

  if (view.kind === "register") {
    return (
      <PaymentRegisterScreen
        session={session}
        initialFilters={view.filters}
        // الرجوع من كشف التاجر يعيد السجل بفلاتره.
        onOpenSupplier={(supplier, filters) => setView({ kind: "payments", supplier, back: { kind: "register", filters } })}
        onBack={() => setView({ kind: "menu" })}
      />
    );
  }

  if (view.kind === "balance") {
    return (
      <SupplierBalanceView
        client={client}
        session={session}
        suppliers={suppliers}
        initial={view.supplier}
        onOpen={(invoiceId, supplier) => setView({ kind: "edit", invoiceId, back: { kind: "balance", supplier } })}
        onBack={() => setView({ kind: "menu" })}
      />
    );
  }

  return (
    <section className="card home-menu purchases" dir="rtl" aria-label="الفواتير والتجار">
      <ScreenHeader title="الفواتير والتجار" onBack={onBack} />
      {backup ? (
        <div className="draft-restore" role="alert">
          <span>
            فاتورة شراء لم يكتمل حفظها على الخادم{backup.data.invoiceNumber ? ` (رقم ${backup.data.invoiceNumber})` : ""}: {backup.data.supplier || "بلا تاجر"}، {backup.data.lines.length} صنف، آخر تعديل {timeOf(backup.savedAt)}.
          </span>
          <button type="button" className="primary-button" onClick={() => setView({ kind: "edit", invoiceId: backup.data.invoiceId, back: { kind: "menu" }, nonce: Date.now(), restore: backup.data })}>استعادة</button>
          <button type="button" onClick={() => { clearDraftBackup(PURCHASE_BACKUP_KEY); setBackup(null); }}>تجاهل</button>
        </div>
      ) : null}
      <div className="home-nav">
        <button className="home-nav-card" type="button" data-screen="purchases.new" onClick={() => setView({ kind: "edit", invoiceId: null, back: { kind: "menu" }, nonce: Date.now() })}>
          <span className="home-nav-icon" aria-hidden="true"><Plus /></span>
          <span><strong>إضافة فاتورة</strong><small>فاتورة شراء جديدة من تاجر</small></span>
        </button>
        <button className="home-nav-card" type="button" data-screen="purchases.browse" onClick={() => setView({ kind: "browse" })}>
          <span className="home-nav-icon" aria-hidden="true"><ReceiptText /></span>
          <span><strong>استعراض الفواتير</strong><small>فتح فاتورة وتثبيتها أو إلغاء تثبيتها</small></span>
        </button>
        <button className="home-nav-card" type="button" data-screen="purchases.balance" onClick={() => setView({ kind: "balance", supplier: "" })}>
          <span className="home-nav-icon" aria-hidden="true"><Scale /></span>
          <span><strong>رصيد التاجر</strong><small>فواتير التاجر ودفعاته ورصيده</small></span>
        </button>
        <button className="home-nav-card" type="button" data-screen="purchases.payments" onClick={() => setView({ kind: "payments" })}>
          <span className="home-nav-icon" aria-hidden="true"><Wallet /></span>
          <span><strong>دفع التجار</strong><small>دفعة بشيك وتوزيعها على فواتير التاجر</small></span>
        </button>
        <button className="home-nav-card" type="button" data-screen="purchases.register" onClick={() => setView({ kind: "register" })}>
          <span className="home-nav-icon" aria-hidden="true"><Banknote /></span>
          <span><strong>الدفعات</strong><small>كل ما دُفع للتجار وغيرهم، نقداً وشيكات</small></span>
        </button>
      </div>
    </section>
  );
}

// ---------------------------------------------------------------------------
// إدخال الفاتورة
// ---------------------------------------------------------------------------

type Confirm = "approve" | "unapprove" | "delete" | "leave" | "transfer" | null;

/** الخانات بترتيب Enter: التاجر ← رقم فاتورة التاجر ← طريقة الدفع ← التاريخ ← الملاحظات ← رقم الصنف. */
const ENTRY_STEP = 6;

/** الأرقام العربية الهندية تُقرأ لاتينية، فتطابق رقم الصنف المخزَّن. */
function latinDigits(text: string): string {
  return text.replace(/[٠-٩]/g, (digit) => String(digit.charCodeAt(0) - 0x0660)).replace(/[۰-۹]/g, (digit) => String(digit.charCodeAt(0) - 0x06f0));
}

function focusStep(step: number) {
  const field = document.querySelector<HTMLInputElement | HTMLSelectElement>(`[data-step="${step}"]`);
  if (!field) return;
  field.focus();
  if (field instanceof HTMLInputElement && field.type !== "date") field.select();
}

function focusLine(key: string, field: "quantity" | "cost" | "total"): boolean {
  const input = document.querySelector<HTMLInputElement>(`[data-line="${key}"][data-field="${field}"]`);
  if (!input) return false;
  input.focus();
  input.select();
  return document.activeElement === input;
}

function InvoiceEditor({ client, session, userName, invoiceId, restore, suppliers, onSaved, onSupplierBalance, onSupplierPayment, onNew, onOpenInvoice, onBack }: {
  client: PurchaseClient;
  session: DeviceSession;
  userName: string;
  invoiceId: string | null;
  restore: PurchaseDraftBackup | null;
  suppliers: string[];
  onSaved: () => void;
  onSupplierBalance: (supplier: string) => void;
  onSupplierPayment: (supplier: string, invoiceId: string | null) => void;
  onNew: () => void;
  /** فتح فاتورة أخرى (الأصلية من المرتجع أو المرتجع من الأصلية)؛ الرجوع يعيد إلى هذه. */
  onOpenInvoice: (invoiceId: string) => void;
  onBack: () => void;
}) {
  const [invoice, setInvoice] = useState<PurchaseInvoice | null>(null);
  const [supplier, setSupplier] = useState("");
  const [supplierInvoice, setSupplierInvoice] = useState("");
  const [payment, setPayment] = useState<PaymentMethod>("Credit");
  const [date, setDate] = useState(today());
  const [notes, setNotes] = useState("");
  const [lines, setLines] = useState<DraftLine[]>([]);
  const [dirty, setDirty] = useState(false);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState("");
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [confirm, setConfirm] = useState<Confirm>(null);
  const [entry, setEntry] = useState("");
  const [choices, setChoices] = useState<PurchaseItemInfo[] | null>(null);
  const [searchOpen, setSearchOpen] = useState(false);
  const [itemsOpen, setItemsOpen] = useState(false);
  const [preview, setPreview] = useState<string | null>(null);
  const [highlight, setHighlight] = useState<string | null>(null);
  // سطر المرتجع المفتوحة له شاشة اختيار الفواتير.
  const [returnFor, setReturnFor] = useState<string | null>(null);
  const [keyboardVisible] = useFullKeyboardVisible();
  const desktopKeyboard = typeof window.matchMedia === "function" && window.matchMedia("(pointer: fine) and (hover: hover)").matches;
  const entryRef = useRef<HTMLInputElement>(null);
  const phone = isPhoneUi();
  // التركيز المطلوب بعد رسم السطر: الإضافة من خانة رقم الصنف تتم بعد ردّ الخادم، فقد لا يكون السطر مرسوماً بعد.
  const pendingFocus = useRef<{ key: string; field: "quantity" | "cost" } | null>(null);
  const itemClient = useMemo(() => createItemClient(session), [session]);
  const itemFormClient = useMemo(() => createItemCreateClient(session), [session]);
  const approved = invoice?.status === "Approved";
  const legacy = invoice?.legacy === true;
  const otherDevice = invoice?.otherDevice === true;
  const viewOnly = legacy || otherDevice;
  // الحفظ التلقائي: كل تعديل يزيد revision؛ الحفظ ينجح «كاملاً» إن لم يتغير شيء أثناءه.
  const [revision, setRevision] = useState(0);
  const revisionRef = useRef(0);
  const [retryTick, setRetryTick] = useState(0);
  const [autosave, setAutosave] = useState<AutosaveState>({ kind: "idle" });
  const queue = useSerialQueue();
  // معرّف الفاتورة على الخادم يُقرأ لحظة تنفيذ الحفظ، فحفظان متتاليان لفاتورة جديدة لا ينشئان فاتورتين.
  const invoiceIdRef = useRef<string | null>(invoiceId);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);

  const fill = useCallback((loaded: PurchaseInvoice, known: DraftLine[] = []) => {
    invoiceIdRef.current = loaded.invoiceId;
    setInvoice(loaded);
    setSupplier(loaded.supplierName);
    setSupplierInvoice(loaded.supplierInvoiceNumber ?? "");
    setPayment(loaded.paymentMethod);
    setDate(loaded.invoiceDate);
    setNotes(loaded.notes ?? "");
    setLines(toDraftLines(loaded, known));
    setDirty(false);
  }, []);

  /** نسخة الجهاز من فاتورة استُعيدت: تحل محل ما على الخادم وتُحفظ تلقائياً. */
  const applyRestore = useCallback((data: PurchaseDraftBackup) => {
    setSupplier(data.supplier);
    setSupplierInvoice(data.supplierInvoice);
    setPayment(data.payment);
    setDate(data.date);
    setNotes(data.notes);
    setLines(data.lines);
    setDirty(true);
    revisionRef.current += 1;
    setRevision(revisionRef.current);
  }, []);

    useEffect(() => {
    let alive = true;
    setLoading(true);
    // فاتورة جديدة: لا يُحجز لها رقم عند الفتح (قد تُتجاهل). يُحجز رقم الشركة عند أول حفظ.
    (invoiceId ? client.get(invoiceId) : Promise.resolve(null))
      .then((loaded) => {
        if (!alive) return;
        if (loaded) fill(loaded);
        if (restore && (!loaded || loaded.status === "Draft")) applyRestore(restore);
        else if (restore) clearDraftBackup(PURCHASE_BACKUP_KEY);
      })
      .catch((cause) => { if (alive) setError(message(cause, "تعذر تحميل الفاتورة.")); })
      .finally(() => {
        if (!alive) return;
        setLoading(false);
        window.setTimeout(() => focusStep(1), 0);
      });
    return () => { alive = false; };
  }, [client, fill, applyRestore, invoiceId, restore]);

  const applyPendingFocus = useCallback(() => {
    const wanted = pendingFocus.current;
    if (wanted && focusLine(wanted.key, wanted.field)) pendingFocus.current = null;
  }, []);

  function requestLineFocus(key: string, field: "quantity" | "cost") {
    pendingFocus.current = { key, field };
    applyPendingFocus();
    for (const delay of [0, 40, 120, 300]) window.setTimeout(applyPendingFocus, delay);
  }

  useEffect(() => {
    applyPendingFocus();
  }, [lines, searchOpen, choices, applyPendingFocus]);

  const total = invoiceTotal(lines);

  // رصيد التاجر قبل هذه الفاتورة: للعرض فقط، خارج مسار التنقل بين الخانات.
  const balanceSupplier = exactSupplier(suppliers, supplier) ?? "";
  const invoiceKey = invoice?.invoiceId ?? null;
  const [previous, setPrevious] = useState<{ supplier: string; amount: number | null; failed?: boolean } | null>(null);
  useEffect(() => {
    if (!balanceSupplier) { setPrevious(null); return; }
    let alive = true;
    const timer = window.setTimeout(() => {
      setPrevious({ supplier: balanceSupplier, amount: null });
      client.balance(balanceSupplier)
        .then((data) => { if (alive) setPrevious({ supplier: balanceSupplier, amount: balanceBefore(data, invoiceKey) }); })
        .catch(() => { if (alive) setPrevious({ supplier: balanceSupplier, amount: null, failed: true }); });
    }, 350);
    return () => { alive = false; window.clearTimeout(timer); };
  }, [client, balanceSupplier, invoiceKey]);
  const firstError = lines.map((line) => lineError(line)).find(Boolean) ?? "";
  // الفاتورة كما حُفظت على الخادم فارغة: الخروج بدون حفظ يحذفها.
  const emptyDraft = !!invoice && invoice.status === "Draft" && invoice.lines.length === 0 && !invoice.supplierName;

  function touch() {
    setDirty(true);
    setInfo("");
    revisionRef.current += 1;
    setRevision(revisionRef.current);
  }

  function request(): Omit<SaveInvoiceRequest, "invoiceId"> {
    return {
      supplierName: exactSupplier(suppliers, supplier) ?? supplier.trim(),
      supplierInvoiceNumber: supplierInvoice,
      paymentMethod: payment,
      invoiceDate: date || today(),
      notes,
      lines: lines.map((line) => ({
        itemId: line.item.itemId,
        quantity: parseAmount(line.quantity) ?? 0,
        unitCost: parseAmount(line.unitCost) ?? 0,
        lineTotal: typedTotal(line) ?? undefined,
        ...(isReturnLine(line)
          ? {
              links: (line.links ?? []).map((link) => ({
                sourceInvoiceId: link.sourceInvoiceId,
                quantity: link.quantity,
                sourceInvoiceNumber: link.sourceInvoiceNumber,
                sourceSupplierInvoiceNumber: link.sourceSupplierInvoiceNumber,
                sourceInvoiceDate: link.sourceInvoiceDate,
                unitCost: link.unitCost,
              })),
            }
          : {}),
      })),
    };
  }

  // نسخة فورية على هذا الجهاز مع كل تعديل (لا تنتظر الشبكة)، وتُمسح حين يكتمل الحفظ على الخادم.
  useEffect(() => {
    if (!dirty || approved || loading) return;
    writeDraftBackup<PurchaseDraftBackup>(PURCHASE_BACKUP_KEY, {
      invoiceId: invoiceIdRef.current,
      invoiceNumber: invoice?.invoiceNumber ?? null,
      supplier,
      supplierInvoice,
      payment,
      date,
      notes,
      lines,
    });
  }, [dirty, approved, loading, invoice, supplier, supplierInvoice, payment, date, notes, lines]);

  // الحفظ التلقائي على الخادم بعد توقف الكتابة لحظات: في الخلفية، بلا شاشة انتظار. لا يحجز رقماً لفاتورة بلا أصناف.
  const canAutosave = dirty && !approved && !loading && !!supplier.trim() && lines.length > 0 && !firstError;
  useAutosaveTimer(revision * 1000 + retryTick, canAutosave, () => void autoSave());

  function autoSave(): Promise<PurchaseInvoice | null> {
    const body = request();
    const startedAt = revisionRef.current;
    return queue(async () => {
      if (!mounted.current) return null;
      const isNew = !invoiceIdRef.current;
      setAutosave({ kind: "saving" });
      try {
        const saved = await client.save({ ...body, invoiceId: invoiceIdRef.current }, { quick: true });
        invoiceIdRef.current = saved.invoiceId;
        if (!mounted.current) return saved;
        // الرأس فقط: الأسطر في النموذج تبقى كما يكتبها المستخدم.
        setInvoice(saved);
        if (revisionRef.current === startedAt) {
          setDirty(false);
          clearDraftBackup(PURCHASE_BACKUP_KEY);
        }
        setAutosave({ kind: "saved", at: new Date() });
        if (isNew) onSaved();
        return saved;
      } catch (cause) {
        if (mounted.current) {
          setAutosave({ kind: "failed", message: message(cause, "تعذر الحفظ") });
          window.setTimeout(() => { if (mounted.current) setRetryTick((value) => value + 1); }, AUTOSAVE_RETRY_MS);
        }
        return null;
      }
    });
  }

  function updateLine(key: string, change: (line: DraftLine) => DraftLine) {
    setLines((current) => current.map((line) => (line.key === key ? change(line) : line)));
    touch();
  }

  function addItem(item: PurchaseItemInfo) {
    if (!supplier.trim()) { setSearchOpen(false); setError("اختر التاجر أو اكتب اسمه قبل إدخال الأصناف."); focusStep(1); return; }
    setChoices(null);
    setSearchOpen(false);
    setEntry("");
    if (!item.valid) {
      setError(`سلسلة وحدات الصنف ${item.itemNumber} غير صالحة. صحّح وحداته أولاً.`);
      return;
    }
    const existing = lines.find((line) => line.item.itemId === item.itemId);
    if (existing) {
      setError(`الصنف ${item.itemNumber} موجود في الفاتورة. عدّل كميته.`);
      setHighlight(existing.key);
      requestLineFocus(existing.key, "quantity");
      return;
    }
    setError("");
    const key = `new-${item.itemId}-${Date.now()}`;
    setLines((current) => [...current, { key, item, quantity: "1", unitCost: "" }]);
    setHighlight(key);
    touch();
    requestLineFocus(key, "quantity");
  }

  async function addByEntry() {
    const text = latinDigits(entry.trim());
    if (!text || approved) return;
    if (!supplier.trim()) { setError("اختر التاجر أو اكتب اسمه قبل إدخال الأصناف."); focusStep(1); return; }
    setBusy("search");
    setError("");
    try {
      // خانة رقم الصنف مطابقة تامة لرقم الصنف فقط، ولا يُعتمد ما يشبهه في الاسم. البحث بالاسم من «بحث عن صنف».
      const found = await client.items(text);
      const exact = found.items.filter((item) => item.itemNumber === text);
      if (exact.length === 1) addItem(exact[0]);
      else if (exact.length === 0) { setError(`لا يوجد صنف برقم ${text}. للبحث بالاسم استعمل «بحث عن صنف».`); entryRef.current?.select(); }
      else setChoices(exact);
    } catch (cause) {
      setError(message(cause, "تعذر البحث عن الصنف."));
      entryRef.current?.focus();
    } finally {
      setBusy("");
    }
  }

  /** Enter: رقم الصنف ← الكمية ← سعر الوحدة ← رقم الصنف من جديد. ومن خانات الرأس إلى الخانة التالية. */
  function enterFrom(target: Element | null) {
    if (!(target instanceof HTMLElement)) { focusStep(ENTRY_STEP); return; }
    if (target === entryRef.current) { void addByEntry(); return; }
    const line = target.dataset.line;
    const field = target.dataset.field;
    if (line && field === "quantity") {
      // الكمية السالبة مرتجع للتاجر: Enter يفتح الفواتير التي دخل فيها الصنف من نفس التاجر.
      const current = lines.find((candidate) => candidate.key === line);
      if (current && !approved && isReturnLine(current)) { openReturn(line); return; }
      focusLine(line, "cost");
      return;
    }
    if (line) { focusStep(ENTRY_STEP); return; }
    const step = Number(target.dataset.step);
    if (step > 0 && step < ENTRY_STEP) { focusStep(step + 1); return; }
    focusStep(ENTRY_STEP);
  }

  function openReturn(key: string) {
    if (!supplier.trim()) { setError("اختر التاجر أولاً، ثم اكتب الكمية السالبة."); focusStep(1); return; }
    setError("");
    setReturnFor(key);
  }

  /** بعد اختيار الفواتير: يُحفظ الربط، وتصبح تكلفة المرتجع متوسط تكلفة الفواتير المربوطة (يمكن تعديلها). */
  function applyReturn(key: string, links: ReturnLink[], unitCost: number | null) {
    setReturnFor(null);
    setLines((current) => current.map((line) => (line.key === key
      ? { ...(unitCost !== null ? withCost(line, String(unitCost)) : line), links }
      : line)));
    touch();
    requestLineFocus(key, "cost");
  }

  /** فتح فاتورة مربوطة: التعديلات تُحفظ أولاً. */
  async function openLinked(other: string) {
    if (dirty && !approved && !(await save(true))) return;
    onOpenInvoice(other);
  }

  function onEnterKey(event: ReactKeyboardEvent<HTMLElement>) {
    if (event.key !== "Enter") return;
    event.preventDefault();
    event.stopPropagation();
    enterFrom(event.currentTarget);
  }

  function pressPad(key: string) {
    if (key === "Enter") {
      enterFrom(document.activeElement);
      return;
    }
    if (key === "Del") writeFocused("", true, true);
    else if (key === "BS") writeFocused("", true);
    else writeFocused(key);
  }

  /** quick: بلا معلومات الأصناف من المركز (قبل التثبيت). الأسطر تبقى بمعلوماتها الحالية. */
  async function save(quiet = false, quick = false): Promise<PurchaseInvoice | null> {
    setError("");
    setInfo("");
    if (!approved) {
      if (!supplier.trim()) { setError("اختر التاجر أو اكتب اسمه."); focusStep(1); return null; }
      if (firstError) { setError(firstError); return null; }
    }
    const body = request();
    const known = lines;
    setBusy("save");
    try {
      const saved = await queue(() => client.save({ ...body, invoiceId: invoiceIdRef.current }, { quick }));
      fill(saved, known);
      clearDraftBackup(PURCHASE_BACKUP_KEY);
      setAutosave({ kind: "idle" });
      onSaved();
      if (!quiet) setInfo("تم الحفظ بنجاح.");
      return saved;
    } catch (cause) {
      setError(message(cause, "تعذر حفظ الفاتورة."));
      return null;
    } finally {
      setBusy("");
    }
  }

  async function approve() {
    setConfirm(null);
    const known = lines;
    const saved = dirty || !invoice || invoice.lines.length !== lines.length ? await save(true, true) : invoice;
    if (!saved) return;
    setBusy("approve");
    setError("");
    try {
      const result = await queue(() => client.approve(saved.invoiceId));
      fill(result, known);
      clearDraftBackup(PURCHASE_BACKUP_KEY);
      setAutosave({ kind: "idle" });
      onSaved();
      const returned = result.lines.some((line) => line.quantity < 0);
      setInfo(result.centralPending > 0
        ? "ثُبّتت الفاتورة وتغيّرت الكمية والتكلفة على هذا الجهاز. قيد التاجر وتكلفة باقي الفروع بانتظار الإرسال إلى المركز."
        : returned
          ? "ثُبّت المرتجع: نقصت الكميات وأُعيد حساب التكلفة في كل الفروع، وخُصم المبلغ من رصيد التاجر ومن الفواتير المربوطة."
          : "ثُبّتت الفاتورة: زادت الكميات وتحدّثت التكلفة في كل الفروع وأُضيفت إلى رصيد التاجر.");
    } catch (cause) {
      setError(message(cause, "تعذر تثبيت الفاتورة."));
    } finally {
      setBusy("");
    }
  }

  async function unapprove() {
    setConfirm(null);
    if (!invoice) return;
    setBusy("unapprove");
    setError("");
    try {
      const known = lines;
      fill(await queue(() => client.unapprove(invoice.invoiceId)), known);
      setInfo("أُلغي التثبيت: عادت الكميات والتكلفة كما كانت، وخُصمت الفاتورة من رصيد التاجر.");
    } catch (cause) {
      setError(message(cause, "تعذر إلغاء التثبيت."));
    } finally {
      setBusy("");
    }
  }

  async function remove() {
    setConfirm(null);
    if (!invoice) { onBack(); return; }
    setBusy("delete");
    try {
      await queue(() => client.remove(invoice.invoiceId));
      clearDraftBackup(PURCHASE_BACKUP_KEY);
      onSaved();
      onBack();
    } catch (cause) {
      setError(message(cause, "تعذر حذف الفاتورة."));
      setBusy("");
    }
  }

  /** الخروج: الفاتورة الجديدة التي بقيت فارغة تُحذف ولا تبقى في الاستعراض. */
  async function leave() {
    setConfirm(null);
    clearDraftBackup(PURCHASE_BACKUP_KEY);
    if (emptyDraft && invoice) {
      try { await client.remove(invoice.invoiceId); } catch { /* تُحذف من الاستعراض بعد يوم */ }
    }
    onBack();
  }

  /** رجوع: التعديلات تُحفظ أولاً (الحفظ التلقائي)، ولا يُسأل المستخدم إلا إن تعذر حفظها. */
  async function back() {
    if (!dirty) { void leave(); return; }
    if (canAutosave) {
      setBusy("save");
      const saved = await autoSave();
      setBusy("");
      if (saved) { onBack(); return; }
    }
    setConfirm("leave");
  }

  async function retry() {
    setBusy("retry");
    try {
      const result = await client.retryCentral();
      if (invoice) fill(await client.get(invoice.invoiceId));
      setInfo(result.error ? result.error : "وصل كل شيء إلى المركز.");
    } catch (cause) {
      setError(message(cause, "تعذر الإرسال إلى المركز."));
    } finally {
      setBusy("");
    }
  }

  function printDocument(withButton: boolean) {
    return buildPurchaseInvoiceHtml({
      companyName: session.businessName,
      branchName: session.branchName,
      invoiceNumber: invoice?.invoiceNumber ?? null,
      supplierName: supplier,
      supplierInvoiceNumber: supplierInvoice,
      paymentText: PAYMENT_TEXT[payment],
      invoiceDate: date,
      statusText: invoice ? STATUS_TEXT[invoice.status] : STATUS_TEXT.Draft,
      notes,
      userName,
      lines: lines.map((line) => ({
        itemNumber: line.item.itemNumber,
        itemName: line.item.itemName,
        quantity: parseAmount(line.quantity) ?? 0,
        unitCost: parseAmount(line.unitCost) ?? 0,
        lineTotal: lineTotal(line),
      })),
    }, withButton);
  }

  function print() {
    if (!openPrintHtml(printDocument(true))) setError("تعذر فتح نافذة الطباعة. اسمح للمتصفح بفتح النوافذ المنبثقة.");
  }

  async function supplierBalance() {
    const name = exactSupplier(suppliers, supplier) ?? supplier.trim();
    if (!name) { setError("اختر التاجر أولاً."); return; }
    if (dirty && !(await save(true))) return;
    onSupplierBalance(name);
  }

  /** «جديد»: يحفظ الفاتورة الحالية إن تغيّرت (أو يحذفها إن كانت مسودة فارغة) ثم يفتح فاتورة شراء جديدة فارغة. */
  async function newInvoice() {
    if (dirty) {
      if (!(await save(true))) return;
    } else if (emptyDraft && invoice) {
      try { await client.remove(invoice.invoiceId); } catch { /* تُحذف من الاستعراض بعد يوم */ }
    }
    onNew();
  }

  /** «إجراء دفع»: يحفظ الفاتورة إن تغيّرت ثم يفتح شاشة دفع التجار على تاجر هذه الفاتورة. */
  async function supplierPayment() {
    const name = exactSupplier(suppliers, supplier) ?? supplier.trim();
    if (!name) { setError("اختر التاجر أولاً."); focusStep(1); return; }
    let savedId = invoice?.invoiceId ?? null;
    if (dirty) {
      const saved = await save(true);
      if (!saved) return;
      savedId = saved.invoiceId;
    }
    onSupplierPayment(name, savedId);
  }

  const hasReturns = lines.some((line) => isReturnLine(line));
  const allReturns = lines.length > 0 && lines.every((line) => isReturnLine(line));
  const title = invoice
    ? `${allReturns ? "مرتجع للتاجر" : "فاتورة شراء"} رقم ${invoice.invoiceNumber}`
    : allReturns ? "مرتجع للتاجر جديد" : "فاتورة شراء جديدة";
  const returnLine = returnFor ? lines.find((line) => line.key === returnFor) ?? null : null;
  const sourceReturns = invoice?.returns ?? [];
  const actions: { key: string; label: string; icon: typeof Save; disabled?: boolean; tone?: string; run: () => void }[] = [
    { key: "new", label: "جديد", icon: Plus, run: () => void newInvoice() },
    { key: "delete", label: "حذف", icon: Trash2, tone: "is-danger", disabled: !invoice || viewOnly, run: () => setConfirm("delete") },
    { key: "save", label: "حفظ", icon: Save, disabled: (approved && !dirty) || viewOnly, run: () => void save() },
    approved
      ? { key: "unapprove", label: "إلغاء التثبيت", icon: RotateCcw, tone: "is-warning", disabled: viewOnly, run: () => setConfirm("unapprove") }
      : { key: "approve", label: "تثبيت", icon: CircleCheck, tone: "is-success", disabled: lines.length === 0, run: () => setConfirm("approve") },
    { key: "preview", label: "معاينة", icon: Eye, disabled: lines.length === 0, run: () => setPreview(printDocument(false)) },
    { key: "print", label: "طباعة", icon: Printer, disabled: lines.length === 0, run: print },
    { key: "items", label: "الأصناف", icon: Package, run: () => setItemsOpen(true) },
    { key: "balance", label: "رصيد التاجر", icon: Scale, run: () => void supplierBalance() },
    { key: "payment", label: "إجراء دفع", icon: Wallet, run: () => void supplierPayment() },
    { key: "transfer", label: "تحويل الفاتورة", icon: ArrowLeftRight, disabled: !approved || viewOnly || hasReturns, run: () => setConfirm("transfer") },
  ];

  return (
    <section className="new-customer purchase-screen" dir="rtl" aria-label={title} data-own-enter="">
      {itemsOpen ? null : <ScreenHeader title={title} onBack={() => void back()} />}
      <div className="pos-desktop-shell purchase-layout">
        <div className="pos-main-workspace purchase-main" style={{ position: "relative" }}>
          {loading ? <Waiting label="جاري تجهيز الفاتورة…" /> : null}
          {busy && busy !== "search" ? <Waiting variant="overlay" label="يرجى الانتظار…" /> : null}
          {/* المحتوى وحده يتمرّر، ولوحة الأحرف وشريطها ثابتان أسفل الشاشة. */}
          <div className="purchase-body">
            <div className="purchase-header is-compact-phone">
              <label className="purchase-field purchase-number">رقم الفاتورة
                <input value={invoice ? String(invoice.invoiceNumber) : loading ? "…" : "عند الحفظ"} readOnly aria-readonly="true" tabIndex={-1} />
              </label>
              <SupplierField step={1} value={supplier} suppliers={suppliers} disabled={approved} onChange={(value) => { setSupplier(value); touch(); }} onEnter={() => focusStep(2)} />
              <label className="purchase-field">رقم فاتورة التاجر (اختياري)
                <input data-step={2} value={supplierInvoice} maxLength={100} onKeyDown={onEnterKey} onFocus={(event) => event.currentTarget.select()} onChange={(event) => { setSupplierInvoice(event.target.value); touch(); }} />
              </label>
              <label className="purchase-field">طريقة الدفع
                <select data-step={3} value={payment} onKeyDown={onEnterKey} onChange={(event) => { setPayment(event.target.value as PaymentMethod); touch(); }}>
                  {(Object.keys(PAYMENT_TEXT) as PaymentMethod[]).map((method) => <option key={method} value={method}>{PAYMENT_TEXT[method]}</option>)}
                </select>
              </label>
              <label className="purchase-field">التاريخ
                <DateInput data-step={4} value={date} disabled={approved} onKeyDown={onEnterKey} onChange={(event) => { setDate(event.target.value); touch(); }} />
              </label>
              <label className="purchase-field purchase-notes">ملاحظات
                <input data-step={5} value={notes} maxLength={1000} onKeyDown={onEnterKey} onChange={(event) => { setNotes(event.target.value); touch(); }} />
              </label>
              {previous ? (
                <div className="purchase-prev-balance" role="status" aria-label="رصيد التاجر السابق">
                  <span>رصيد التاجر السابق</span>
                  <strong>{previous.failed ? "تعذر التحميل" : previous.amount === null ? "…" : money(previous.amount)}</strong>
                  {previous.amount !== null ? <small>بعد هذه الفاتورة {money(round4(previous.amount + total))}</small> : null}
                </div>
              ) : null}
              <div className="purchase-total-box" aria-label="مجموع الفاتورة">
                <span>المجموع · {lines.length} صنف</span>
                <strong>{money(total)}</strong>
              </div>
            </div>

            {invoice ? (
              <div className={approved ? "purchase-status is-approved" : "purchase-status"}>
                {approved ? <CheckCheck aria-hidden="true" /> : <Pencil aria-hidden="true" />}
                <strong>{STATUS_TEXT[invoice.status]}</strong>
                {approved && invoice.approvedAt ? <span>ثبّتها {invoice.approvedByName ?? "—"} في {formatDateTime(invoice.approvedAt)}</span> : null}
                {!approved && invoice.unapprovedAt ? <span>أُلغي تثبيتها ({invoice.unapprovedByName ?? "—"}، {formatDateTime(invoice.unapprovedAt)})</span> : null}
                {invoice.createdByName ? <span>أدخلها {invoice.createdByName}</span> : null}
                {legacy ? <span>مستوردة من النظام القديم (للعرض: لم تُضف كمياتها للمخزون ولم تغيّر التكاليف)</span> : null}
                {otherDevice ? <span>أُدخلت على جهاز آخر (للعرض هنا: التعديل وإلغاء التثبيت من الجهاز الذي أدخلها)</span> : null}
                {invoice.centralPending > 0 ? (
                  <span className="purchase-central-inline">
                    قيد التاجر وتكلفة باقي الفروع لم تصل المركز بعد.{invoice.centralError ? ` (${invoice.centralError})` : ""}
                    <button type="button" onClick={() => void retry()}><RefreshCw aria-hidden="true" />إعادة الإرسال</button>
                  </span>
                ) : null}
              </div>
            ) : null}

            {sourceReturns.length > 0 ? (
              <div className="purchase-returns-strip" role="group" aria-label="المرتجعات على هذه الفاتورة">
                <span className="purchase-returns-title"><RotateCcw aria-hidden="true" />مرتجعات على هذه الفاتورة</span>
                {sourceReturns.map((row) => (
                  <button key={row.invoiceId} type="button" className="purchase-return-chip" onClick={() => void openLinked(row.invoiceId)}>
                    <strong>مرتجع {row.invoiceNumber}</strong>
                    <span>{formatDate(row.invoiceDate)} · {money(row.amount)}</span>
                    <span className={row.status === "Approved" ? "purchase-badge is-approved" : "purchase-badge"}>{STATUS_TEXT[row.status]}</span>
                    <small>{row.items.map((item) => `${item.itemNumber} × ${qty(item.quantity)}`).join("، ")}</small>
                  </button>
                ))}
              </div>
            ) : null}

            {!approved ? (
              <div className="pos-toolbar purchase-toolbar">
                <form className="pos-fast purchase-entry-form" onSubmit={(event) => { event.preventDefault(); void addByEntry(); }}>
                  {/* على الهاتف لا تسمية خارج الخانة: اسمها بخط فاهي داخلها فتأخذ عرض الشاشة كاملاً. */}
                  {phone ? null : <label htmlFor="purchase-entry">رقم الصنف</label>}
                  <ScanWrap onScan={(code) => { setEntry(code); setChoices(null); }} then="submit">
                    <input
                      id="purchase-entry"
                      ref={entryRef}
                      data-step={ENTRY_STEP}
                      dir="ltr"
                      autoComplete="off"
                      aria-label="رقم الصنف"
                      value={entry}
                      placeholder={phone ? "رقم الصنف" : "أدخل رقم الصنف..."}
                      onKeyDown={onEnterKey}
                      onChange={(event) => { setEntry(event.target.value); setChoices(null); }}
                    />
                  </ScanWrap>
                  <button className="nav-button" type="submit" disabled={!entry.trim() || busy === "search"}><CirclePlus aria-hidden="true" />إضافة</button>
                </form>
                <button className="nav-button" type="button" onClick={() => { if (!supplier.trim()) { setError("اختر التاجر أو اكتب اسمه قبل إدخال الأصناف."); focusStep(1); return; } setSearchOpen(true); }}><Search aria-hidden="true" />بحث عن صنف</button>
              </div>
            ) : null}

            {choices ? (
              <div className="purchase-results" role="listbox" aria-label="نتائج البحث">
                {choices.map((item) => (
                  <button key={item.itemId} type="button" role="option" aria-selected={false} onClick={() => addItem(item)}>
                    <strong>{item.itemNumber}</strong>
                    <span>{item.itemName}</span>
                    <small>التكلفة {money(item.currentCost)} · الكمية {qty(item.onHand)}</small>
                  </button>
                ))}
                <button type="button" className="purchase-results-close" onClick={() => setChoices(null)}><X aria-hidden="true" />إغلاق</button>
              </div>
            ) : null}

            {error ? <p className="form-error" role="alert">{error}</p> : null}
            {info ? <p className="update-result is-ok" role="status">{info}</p> : null}
            {!approved && autosave.kind !== "idle" ? (
              <p className={autosave.kind === "failed" ? "draft-autosave is-failed" : "draft-autosave"} role="status" aria-label="الحفظ التلقائي">{autosaveText(autosave)}</p>
            ) : null}

            <div className="purchase-lines">
              {lines.length === 0 ? <p className="purchase-empty">لا توجد أصناف بعد. أدخل رقم الصنف أو استعمل «بحث عن صنف».</p> : (
                <table>
                  <thead>
                    <tr>
                      <th>#</th>
                      <th>الصنف</th>
                      <th>الكمية</th>
                      <th>التكلفة</th>
                      <th>الإجمالي</th>
                      <th>آخر تكلفة</th>
                      <th>{approved ? "التكلفة قبل ← بعد" : "معلومات"}</th>
                      {!approved ? <th aria-label="حذف" /> : null}
                    </tr>
                  </thead>
                  <tbody>
                    {lines.map((line, index) => {
                      const source = invoice?.lines.find((candidate) => candidate.lineId === line.key);
                      const problem = approved ? "" : lineError(line);
                      const warning = priceWarning(line);
                      const isReturn = isReturnLine(line);
                      const linkWarning = approved || viewOnly ? "" : returnLinkWarning(line);
                      const returned = source?.returnedQuantity ?? 0;
                      const rowClass = [line.key === highlight ? "is-highlight" : "", isReturn ? "is-return" : ""].filter(Boolean).join(" ") || undefined;
                      return (
                        <tr key={line.key} className={rowClass}>
                          <td>{index + 1}</td>
                          <td className="purchase-item">
                            <strong>{line.item.itemNumber}{isReturn ? <span className="purchase-badge is-return">مرتجع</span> : null}</strong>
                            <span>{line.item.itemName}</span>
                            {line.item.unitsPerItem !== 1 ? <small>= {qty(line.item.unitsPerItem)} × {line.item.ownerItemName}</small> : null}
                            {returned > 0 ? <small className="purchase-returned">أُرجع منها للتاجر {qty(returned)}</small> : null}
                            {isReturn && (line.links ?? []).length > 0 ? (
                              <span className="purchase-return-links">
                                من:
                                {(line.links ?? []).map((link) => (
                                  <button key={link.sourceInvoiceId} type="button" className="purchase-link" onClick={() => void openLinked(link.sourceInvoiceId)}>
                                    {link.sourceInvoiceNumber ?? "؟"} ({qty(link.quantity)})
                                  </button>
                                ))}
                              </span>
                            ) : null}
                            {isReturn && !approved && !viewOnly ? (
                              <button type="button" className="purchase-return-pick" onClick={() => openReturn(line.key)}>
                                <ReceiptText aria-hidden="true" />الفواتير{linkedQuantity(line.links) > 0 ? ` · ${qty(linkedQuantity(line.links))}` : ""}
                              </button>
                            ) : null}
                          </td>
                          <td>
                            {approved ? qty(parseAmount(line.quantity)) : (
                              <input
                                inputMode="decimal"
                                data-line={line.key}
                                data-field="quantity"
                                aria-label={`كمية ${line.item.itemNumber}`}
                                value={line.quantity}
                                aria-invalid={problem.startsWith("الكمية") || undefined}
                                onFocus={(event) => { event.currentTarget.select(); setHighlight(line.key); }}
                                onKeyDown={onEnterKey}
                                onChange={(event) => updateLine(line.key, (current) => withQuantity(current, event.target.value))}
                              />
                            )}
                          </td>
                          <td>
                            {approved ? money(parseAmount(line.unitCost)) : (
                              <input
                                inputMode="decimal"
                                data-line={line.key}
                                data-field="cost"
                                aria-label={`تكلفة ${line.item.itemNumber}`}
                                value={line.unitCost}
                                placeholder="0"
                                aria-invalid={problem.startsWith("أدخل") || undefined}
                                onFocus={(event) => { event.currentTarget.select(); setHighlight(line.key); }}
                                onKeyDown={onEnterKey}
                                onChange={(event) => updateLine(line.key, (current) => withCost(current, event.target.value))}
                              />
                            )}
                          </td>
                          <td>
                            {approved ? money(lineTotal(line)) : (
                              <input
                                inputMode="decimal"
                                data-line={line.key}
                                data-field="total"
                                aria-label={`إجمالي ${line.item.itemNumber}`}
                                value={line.total !== undefined ? line.total : line.unitCost === "" ? "" : String(lineTotal(line))}
                                onFocus={(event) => { event.currentTarget.select(); setHighlight(line.key); }}
                                onBlur={() => {
                                  // إجمالي ممسوح أو غير رقمي لا يثبت: تعود الخانة محسوبة من التكلفة.
                                  if (line.total !== undefined && typedTotal(line) === null) updateLine(line.key, (current) => ({ ...current, total: undefined }));
                                }}
                                onKeyDown={onEnterKey}
                                onChange={(event) => updateLine(line.key, (current) => withTotal(current, event.target.value))}
                              />
                            )}
                          </td>
                          <td className="purchase-last" aria-label={`آخر تكلفة ${line.item.itemNumber}`}>
                            {money(line.item.lastCost)}
                            {line.item.lastSupplier ? <small>{line.item.lastSupplier}</small> : line.item.lastFromItemCard ? <small>من بطاقة الصنف</small> : null}
                          </td>
                          <td className="purchase-info">
                            {approved && source ? (
                              <span>{money(source.previousCost)} ← <strong>{money(source.costAfterLine ?? source.costAfter)}</strong>{source.companyQuantityBefore != null ? <small> (كمية الشركة {qty(source.companyQuantityBefore)})</small> : null}</span>
                            ) : (
                              <>
                                <span>الحالية {money(line.item.currentCost)} · كمية الفرع {qty(line.item.onHand)}{line.item.companyOnHand != null ? ` · الشركة ${qty(line.item.companyOnHand)}` : ""}</span>
                                {line.item.salePrice != null ? <span>سعر البيع {money(line.item.salePrice)}</span> : null}
                                {warning && !isReturn ? <span className="purchase-warning">{warning}</span> : null}
                                {linkWarning ? <span className="purchase-warning">{linkWarning}</span> : null}
                              </>
                            )}
                          </td>
                          {!approved ? (
                            <td>
                              <button type="button" className="purchase-remove" aria-label={`حذف ${line.item.itemNumber}`} onClick={() => { setLines((current) => current.filter((candidate) => candidate.key !== line.key)); touch(); }}>
                                <Trash2 aria-hidden="true" />
                              </button>
                            </td>
                          ) : null}
                        </tr>
                      );
                    })}
                  </tbody>
                </table>
              )}
            </div>
          </div>

          {desktopKeyboard && !itemsOpen ? <KeyboardToggle lettersOnly /> : null}
          {desktopKeyboard && keyboardVisible && !itemsOpen && !searchOpen ? <FullKeyboard withPad={false} onEnter={() => pressPad("Enter")} /> : null}
        </div>

        <aside className="pos-sidebar pos-pro purchase-sidebar" aria-label="الإجراءات" onMouseDown={(event) => { if (event.target instanceof Element && event.target.closest("button")) event.preventDefault(); }}>
          <section className="pos-side-card">
            <h3>الإجراءات</h3>
            <div className="pos-quick-grid purchase-actions-grid">
              {actions.map(({ key, label, icon: Icon, disabled, tone, run }) => (
                <button key={key} type="button" className={tone} disabled={!!busy || loading || disabled} onClick={run}>
                  <Icon aria-hidden="true" /><span>{label}</span>
                </button>
              ))}
            </div>
          </section>
          <PosPadCard onKey={pressPad} className="purchase-pad-card" />
        </aside>
      </div>

      {returnLine ? (
        <ReturnSourcesDialog
          client={client}
          supplier={exactSupplier(suppliers, supplier) ?? supplier.trim()}
          itemId={returnLine.item.itemId}
          itemNumber={returnLine.item.itemNumber}
          itemName={returnLine.item.itemName}
          needed={round4(Math.abs(parseAmount(returnLine.quantity) ?? 0))}
          excludeInvoiceId={invoiceIdRef.current}
          initial={returnLine.links ?? []}
          onConfirm={(links, unitCost) => applyReturn(returnLine.key, links, unitCost)}
          onCancel={() => { const key = returnLine.key; setReturnFor(null); requestLineFocus(key, "quantity"); }}
        />
      ) : null}

      {searchOpen ? <PurchaseItemSearch client={client} onPick={addItem} onClose={() => setSearchOpen(false)} /> : null}

      {itemsOpen ? (
        <div className="purchase-overlay-screen" role="dialog" aria-modal="true" aria-label="الأصناف">
          <main className="workspace">
            <ItemCatalogScreen client={itemClient} formClient={itemFormClient} onHome={() => setItemsOpen(false)} />
          </main>
        </div>
      ) : null}

      {preview ? (
        <div className="purchase-dialog-backdrop" role="presentation">
          <div className="purchase-dialog purchase-preview" role="dialog" aria-modal="true" aria-label="معاينة الفاتورة">
            <iframe title="معاينة الفاتورة" srcDoc={preview} />
            <div className="purchase-dialog-actions">
              <button type="button" className="primary-button" onClick={() => { setPreview(null); print(); }}><Printer aria-hidden="true" />طباعة</button>
              <button type="button" onClick={() => setPreview(null)}>إغلاق</button>
            </div>
          </div>
        </div>
      ) : null}

      {confirm ? (
        <ConfirmDialog
          kind={confirm}
          total={total}
          count={lines.length}
          supplier={supplier}
          approved={approved}
          returns={hasReturns ? (allReturns ? "all" : "some") : "none"}
          onCancel={() => setConfirm(null)}
          onConfirm={() => {
            if (confirm === "approve") void approve();
            else if (confirm === "unapprove") void unapprove();
            else if (confirm === "delete") void remove();
            else if (confirm === "transfer") setConfirm(null);
            else void leave();
          }}
        />
      ) : null}
    </section>
  );
}

function ConfirmDialog({ kind, total, count, supplier, approved, returns = "none", onCancel, onConfirm }: {
  kind: Exclude<Confirm, null>;
  total: number;
  count: number;
  supplier: string;
  approved: boolean;
  returns?: "none" | "some" | "all";
  onCancel: () => void;
  onConfirm: () => void;
}) {
  const text = {
    approve: {
      title: "تثبيت الفاتورة",
      body: `${count} صنف بمجموع ${money(total)} من ${supplier || "التاجر"}. تزيد الكمية في مخزون هذا الفرع، وتُحسب التكلفة الجديدة من كميات كل الفروع وتُحدَّث في كل الفروع، ويُضاف المبلغ إلى رصيد التاجر.`,
      action: "تثبيت",
    },
    unapprove: {
      title: "إلغاء تثبيت الفاتورة",
      body: "تنقص الكمية التي أضافتها الفاتورة، وتعود التكلفة كما كانت قبلها (أو تُعكس إن تغيّرت بعدها)، ويُخصم المبلغ من رصيد التاجر. تبقى الفاتورة مسودة يمكن تعديلها أو حذفها.",
      action: "إلغاء التثبيت",
    },
    delete: {
      title: "حذف الفاتورة",
      body: approved
        ? "الفاتورة مثبّتة: يُلغى تثبيتها أولاً (تنقص الكمية، تعود التكلفة، ويُخصم المبلغ من رصيد التاجر)، ثم تُحذف نهائياً."
        : "تُحذف الفاتورة نهائياً. لا يتغير المخزون ولا رصيد التاجر.",
      action: "حذف",
    },
    leave: { title: "تغييرات غير محفوظة", body: "الخروج بدون حفظ يُضيّع التعديلات.", action: "خروج بدون حفظ" },
    transfer: {
      title: "تحويل الفاتورة",
      body: "تحويل أصناف الفاتورة إلى فرع بسعر التكلفة يأتي في الإصدار القادم، مع شاشة التحويل بين الفروع.",
      action: "حسناً",
    },
  }[kind];
  if (returns === "all" && kind === "approve") {
    text.title = "تثبيت المرتجع";
    text.body = `${count} صنف مرتجع بمبلغ ${money(Math.abs(total))} إلى ${supplier || "التاجر"}. تنقص الكمية من مخزون هذا الفرع، وتُحسب تكلفة الشركة من جديد بالمتوسط المرجّح (تكلفة الكمية الباقية بعد خروج المرتجع بتكلفة فواتيره)، ويُخصم المبلغ من رصيد التاجر ومن الفواتير المربوطة.`;
  } else if (returns === "all" && kind === "unapprove") {
    text.title = "إلغاء تثبيت المرتجع";
    text.body = "تعود الكمية المرتجعة إلى المخزون، وتعود التكلفة كما كانت، ويُعاد المبلغ إلى رصيد التاجر وإلى الفواتير المربوطة. يبقى المرتجع مسودة يمكن تعديلها أو حذفها.";
  }
  const single = kind === "transfer";
  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog" role="dialog" aria-modal="true" aria-label={text.title}>
        <h3>{text.title}</h3>
        <p>{text.body}</p>
        <div className="purchase-dialog-actions">
          <button type="button" className={kind === "approve" || single ? "primary-button" : "purchase-delete"} onClick={onConfirm}>{text.action}</button>
          {single ? null : <button type="button" onClick={onCancel}>رجوع</button>}
        </div>
      </div>
    </div>
  );
}

// ---------------------------------------------------------------------------
// استعراض الفواتير
// ---------------------------------------------------------------------------

function InvoiceBrowser({ client, suppliers, onOpen, onBack }: {
  client: PurchaseClient;
  suppliers: string[];
  onOpen: (invoiceId: string) => void;
  onBack: () => void;
}) {
  const [filters, setFilters] = useState<InvoiceFilters>({ from: monthStart(), to: today(), supplier: "", status: "", search: "" });
  const [rows, setRows] = useState<PurchaseInvoiceSummary[] | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const request = useRef(0);

  const load = useCallback(async (current: InvoiceFilters) => {
    const id = ++request.current;
    setLoading(true);
    setError("");
    try {
      const result = await client.list(current);
      if (id === request.current) setRows(result.invoices);
    } catch (cause) {
      if (id === request.current) setError(message(cause, "تعذر تحميل الفواتير."));
    } finally {
      if (id === request.current) setLoading(false);
    }
  }, [client]);

  useEffect(() => {
    void load(filters);
    // البحث النصي يُرسل بزر «بحث»، والباقي فور تغييره.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [load, filters.from, filters.to, filters.status]);

  const change = (patch: Partial<InvoiceFilters>) => setFilters((current) => ({ ...current, ...patch }));
  const isMonth = filters.from === monthStart() && filters.to === today();
  const filtering = !isMonth || !!filters.supplier.trim() || !!filters.status || !!filters.search.trim();
  const summary = [
    isMonth ? "هذا الشهر" : periodText(filters.from, filters.to, today()),
    filters.status === "Draft" ? "غير مثبّتة" : filters.status === "Approved" ? "مثبّتة" : "",
    filters.search.trim() ? `«${filters.search.trim()}»` : "",
  ].filter(Boolean).join(" · ");
  function chooseSupplier(value: string) {
    change({ supplier: value });
    // على الموبايل زر «بحث» داخل الستارة: اختيار التاجر من القائمة أو مسحه يكفي لتحديث النتائج.
    if (isPhoneUi() && (!value || exactSupplier(suppliers, value) === value)) void load({ ...filters, supplier: value });
  }
  const total = (rows ?? []).filter((row) => row.status === "Approved").reduce((sum, row) => sum + row.totalCost, 0);
  // «لوحة المفاتيح الكاملة القابلة للإخفاء»: الحروف يساراً والأرقام يميناً، وحالتها مشتركة مع كل الشاشات.
  const desktopKeyboard = typeof window.matchMedia === "function" && window.matchMedia("(pointer: fine) and (hover: hover)").matches;
  const [keyboardVisible] = useFullKeyboardVisible();
  const withKeyboard = desktopKeyboard && keyboardVisible;

  return (
    <section className={withKeyboard ? "new-customer sales-review purchases has-keyboard" : "new-customer sales-review purchases"} dir="rtl" aria-label="استعراض الفواتير">
      <ScreenHeader title="استعراض الفواتير" onBack={onBack} />
      <div className="purchases-body" style={{ position: "relative" }}>
        <FloatingFilters
          className="purchase-filters"
          active={filtering}
          summary={summary}
          resetKey={JSON.stringify([filters.from, filters.to, filters.status, rows === null])}
          onSubmit={() => void load(filters)}
          lead={<>
            <label className="purchase-field">من<DateInput value={filters.from} onChange={(event) => change({ from: event.target.value })} /></label>
            <label className="purchase-field">إلى<DateInput value={filters.to} onChange={(event) => change({ to: event.target.value })} /></label>
          </>}
          main={<SupplierField value={filters.supplier} suppliers={suppliers} onChange={chooseSupplier} />}
        >
          <label className="purchase-field">الحالة
            <select value={filters.status} onChange={(event) => change({ status: event.target.value as InvoiceFilters["status"] })}>
              <option value="">الكل</option>
              <option value="Draft">غير مثبّتة</option>
              <option value="Approved">مثبّتة</option>
            </select>
          </label>
          <label className="purchase-field">رقم
            <input value={filters.search} placeholder="الفاتورة، فاتورة التاجر، أو الصنف" onChange={(event) => change({ search: event.target.value })} />
          </label>
          <div className="purchase-filter-tools floating-wide">
            <button type="submit"><Search aria-hidden="true" />بحث</button>
            <button type="button" onClick={() => setFilters({ from: "", to: "", supplier: "", status: "", search: "" })}><X aria-hidden="true" />كل الفواتير</button>
          </div>
        </FloatingFilters>

        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {loading && !rows ? <Waiting label="جاري تحميل الفواتير…" /> : null}
        {loading && rows ? <Waiting variant="overlay" label="جاري التحديث…" /> : null}
        {rows ? (
          <div className="purchase-lines purchase-list">
            {rows.length === 0 ? <p className="purchase-empty">لا توجد فواتير بهذه الشروط.</p> : (
              <table>
                <thead>
                  <tr>
                    <th>الرقم</th>
                    <th>التاريخ</th>
                    <th>الوقت</th>
                    <th>التاجر</th>
                    <th>فاتورة التاجر</th>
                    <th>الدفع</th>
                    <th>الأصناف</th>
                    <th>المجموع</th>
                    <th>الحالة</th>
                  </tr>
                </thead>
                <tbody>
                  {rows.map((row) => (
                    <tr key={row.invoiceId} className="is-clickable" tabIndex={0} onClick={() => onOpen(row.invoiceId)} onKeyDown={(event) => { if (event.key === "Enter") onOpen(row.invoiceId); }}>
                      <td>{row.invoiceNumber}</td>
                      <td>{formatDate(row.invoiceDate)}</td>
                      <td>{timeOf(row.createdAt)}</td>
                      <td>{row.supplierName}</td>
                      <td>{row.supplierInvoiceNumber ?? "—"}</td>
                      <td>{PAYMENT_TEXT[row.paymentMethod]}</td>
                      <td>{row.lineCount}</td>
                      <td>{money(row.totalCost)}</td>
                      <td>
                        <span className={row.status === "Approved" ? "purchase-badge is-approved" : "purchase-badge"}>{STATUS_TEXT[row.status]}</span>
                        {row.legacy ? <span className="purchase-badge">قديمة</span> : null}
                        {row.otherDevice ? <span className="purchase-badge" title="أُدخلت على جهاز آخر">من جهاز آخر</span> : null}
                        {(row.returnLines ?? 0) > 0 ? <span className="purchase-badge is-return">مرتجع</span> : null}
                        {(row.returnCount ?? 0) > 0 ? <span className="purchase-badge is-returned" title="مربوط بها مرتجع للتاجر">عليها مرتجع{(row.returnCount ?? 0) > 1 ? ` (${row.returnCount})` : ""}</span> : null}
                        {row.centralPending > 0 ? <span className="purchase-badge is-pending" title={row.centralError ?? undefined}>بانتظار المركز</span> : null}
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            )}
            {rows.length > 0 ? <p className="purchase-sum">مجموع المثبّت: <strong>{money(total)}</strong></p> : null}
          </div>
        ) : null}
      </div>
      {desktopKeyboard ? <KeyboardToggle /> : null}
      {withKeyboard ? <FullKeyboard onEnter={() => void load(filters)} /> : null}
    </section>
  );
}

// ---------------------------------------------------------------------------
// رصيد التاجر
// ---------------------------------------------------------------------------

/** سطر تفاصيل الدفعة تحت بيانها: البنك، الاستحقاق، الفواتير المغطاة بمبالغها، المستلم، والإلغاء. */
/** بيان القيد: قيد المرتجع «مرتجع N من فاتورة M»، والباقي حسب نوعه ورقم الشيك أو الفاتورة. */
function ledgerLabel(entry: LedgerEntry): string {
  if (entry.returnInvoiceNumber != null && (entry.entryType === "Return" || entry.entryType === "ReturnReversal")) {
    return `${ledgerEntryText(entry.entryType, null)} ${entry.returnInvoiceNumber} من فاتورة ${entry.invoiceNumber ?? "؟"}`;
  }
  return `${ledgerEntryText(entry.entryType, entry.payment?.method)} ${entry.payment?.chequeNumber ?? entry.invoiceNumber ?? ""}`.trim();
}

/** الفاتورة التي يفتحها القيد: فاتورة المرتجع لقيد المرتجع، وإلا فاتورة القيد. */
function ledgerInvoice(entry: LedgerEntry): string | null {
  return entry.returnInvoiceId ?? entry.invoiceId ?? null;
}

function paymentDetail(payment: LedgerPayment, entryType: LedgerEntryType): string {
  const parts: string[] = [];
  if ((payment.method === "Cheque" || payment.method === "ExternalCheque") && payment.bankName) parts.push(payment.bankName);
  if (payment.chequeSource) parts.push(`المصدر: ${payment.chequeSource}`);
  if (payment.dueDate) parts.push(`يستحق ${formatDate(payment.dueDate)}`);
  parts.push(payment.invoices.length === 0
    ? "على الحساب"
    : `الفواتير: ${payment.invoices.map((line) => `${line.invoiceNumber ?? "؟"} (${money(line.amount)})`).join("، ")}`);
  if (payment.receiverName) parts.push(`المستلم: ${payment.receiverName}`);
  if (entryType === "Payment" && payment.status === "Reversed") parts.push("أُلغيت لاحقاً");
  if (entryType === "PaymentReversal" && payment.reverseReason) parts.push(`السبب: ${payment.reverseReason}`);
  if (payment.notes) parts.push(payment.notes);
  return parts.join(" · ");
}

/** «عرض القيد»: كل تفاصيل السطر، وللدفعة طريقتها وبنكها ورقم الشيك واستحقاقه ومصدره وصورته. */
function LedgerEntryDialog({ entry, client, imageVersion, busy, onImage, onError, onOpenInvoice, onClose }: {
  entry: LedgerEntry;
  client: SupplierPaymentClient;
  imageVersion: number;
  busy: boolean;
  onImage: (image: { contentType: string; data: string }) => void;
  onError: (message: string) => void;
  onOpenInvoice?: () => void;
  onClose: () => void;
}) {
  const payment = entry.payment;
  const rows: [string, string][] = [
    ["البيان", ledgerLabel(entry)],
    ["التاريخ", `${formatDate(entry.entryDate)} ${timeOf(entry.createdAt)}`],
    ["المبلغ", money(entry.amount)],
    ["الرصيد بعده", money(entry.balance)],
    ["الفرع", entry.branchName ?? "—"],
    ["بواسطة", entry.createdByName ?? "—"],
  ];
  if (entry.supplierInvoiceNumber) rows.push(["فاتورة التاجر", entry.supplierInvoiceNumber]);
  if (entry.returnInvoiceNumber != null) {
    rows.push(["فاتورة المرتجع", String(entry.returnInvoiceNumber)]);
    rows.push(["الفاتورة الأصلية", String(entry.invoiceNumber ?? "—")]);
  }
  if (payment) {
    rows.push(["طريقة الدفع", SUPPLIER_PAYMENT_METHOD_TEXT[payment.method] ?? payment.method]);
    if (payment.bankName) rows.push(["البنك", payment.bankName]);
    if (payment.chequeNumber) rows.push(["رقم الشيك", payment.chequeNumber]);
    if (payment.dueDate) rows.push(["تاريخ الاستحقاق", formatDate(payment.dueDate)]);
    if (payment.chequeSource) rows.push(["مصدر الشيك", payment.chequeSource]);
    if (payment.receiverName) rows.push(["المستلم", payment.receiverName]);
    rows.push(["الفواتير", payment.invoices.length === 0 ? "على الحساب" : payment.invoices.map((line) => `${line.invoiceNumber ?? "؟"} (${money(line.amount)})`).join("، ")]);
    rows.push(["الحالة", payment.status === "Reversed" ? `ملغاة${payment.reversedByName ? ` — ${payment.reversedByName}` : ""}${payment.reverseReason ? ` (${payment.reverseReason})` : ""}` : "نشطة"]);
    if (payment.notes) rows.push(["ملاحظات", payment.notes]);
  } else if (entry.notes) {
    rows.push(["ملاحظات", entry.notes]);
  }
  const canImage = !!payment && payment.method !== "Cash" && payment.method !== "Prepaid";
  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog ledger-entry-dialog" role="dialog" aria-modal="true" aria-label="عرض القيد">
        <h3>عرض القيد</h3>
        <dl className="ledger-entry-details">
          {rows.map(([label, value]) => (
            <div key={label}><dt>{label}</dt><dd>{value}</dd></div>
          ))}
        </dl>
        {payment?.hasImage ? <PaymentImage client={client} paymentId={payment.paymentId} version={imageVersion} /> : canImage ? <p className="purchase-hint">لا توجد صورة لهذه الدفعة.</p> : null}
        <div className="purchase-dialog-actions">
          {canImage ? <ChequeImageButton label={payment?.hasImage ? "تعديل الصورة" : "إضافة صورة"} disabled={busy} onPicked={onImage} onError={onError} /> : null}
          {onOpenInvoice ? <button type="button" onClick={onOpenInvoice}>فتح الفاتورة</button> : null}
          <button type="button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </div>
  );
}

const LEDGER_KIND_TEXT: Record<string, string> = { invoices: "فواتير", returns: "مرتجعات", payments: "دفعات", opening: "رصيد افتتاحي" };
const LEDGER_METHOD_TEXT: Record<string, string> = { Cash: "نقدي", Cheque: "شيكات", ExternalCheque: "شيكات خارجية" };

function SupplierBalanceView({ client, session, suppliers, initial, onOpen, onBack }: {
  client: PurchaseClient;
  session: DeviceSession;
  suppliers: string[];
  initial: string;
  onOpen: (invoiceId: string, supplier: string) => void;
  onBack: () => void;
}) {
  const [supplier, setSupplier] = useState(initial);
  const [data, setData] = useState<SupplierBalance | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState("");
  const [filters, setFilters] = useState<LedgerFilters>(EMPTY_LEDGER_FILTERS);
  const payments = useMemo<SupplierPaymentClient>(() => createSupplierPaymentClient(session), [session]);
  // «عرض القيد»: تفاصيل السطر وصورة الشيك. imageVersion يعيد تحميل الصورة بعد تعديلها.
  const [shownEntry, setShownEntry] = useState<LedgerEntry | null>(null);
  const [imageVersion, setImageVersion] = useState(0);
  const [imageBusy, setImageBusy] = useState("");
  const [notice, setNotice] = useState("");
  const desktopKeyboard = typeof window.matchMedia === "function" && window.matchMedia("(pointer: fine) and (hover: hover)").matches;
  const [keyboardVisible] = useFullKeyboardVisible();
  const withKeyboard = desktopKeyboard && keyboardVisible;

  useEffect(() => {
    if (initial.trim()) void load(initial);
    // يُحمَّل مرة واحدة عند الرجوع من فاتورة فُتحت من الرصيد.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  async function saveImage(entry: LedgerEntry, image: { contentType: string; data: string }) {
    const payment = entry.payment;
    if (!payment) return;
    setImageBusy(payment.paymentId);
    setError("");
    setNotice("");
    try {
      await payments.uploadImage(payment.paymentId, image);
      setImageVersion((value) => value + 1);
      setNotice("حُفظت صورة الدفعة.");
      const mark = (item: LedgerEntry): LedgerEntry =>
        item.payment?.paymentId === payment.paymentId ? { ...item, payment: { ...item.payment, hasImage: true } } : item;
      setData((current) => (current ? { ...current, entries: current.entries.map(mark) } : current));
      setShownEntry((current) => (current ? mark(current) : current));
    } catch (cause) {
      setError(message(cause, "تعذر حفظ الصورة."));
    } finally {
      setImageBusy("");
    }
  }

  async function load(name: string) {
    const chosen = exactSupplier(suppliers, name) ?? name.trim();
    if (!chosen) { setError("اختر التاجر."); return; }
    setLoading(true);
    setError("");
    setNotice("");
    try {
      setData(await client.balance(chosen));
    } catch (cause) {
      setData(null);
      setError(message(cause, "تعذر تحميل رصيد التاجر."));
    } finally {
      setLoading(false);
    }
  }

  const change = (patch: Partial<LedgerFilters>) => setFilters((current) => ({ ...current, ...patch }));
  const filtering = ledgerFiltersActive(filters);
  const ledgerSummary = [
    filters.from || filters.to ? periodText(filters.from, filters.to, today()) : "",
    filters.kind ? LEDGER_KIND_TEXT[filters.kind] : "",
    filters.method ? LEDGER_METHOD_TEXT[filters.method] : "",
    filters.cheque?.trim() ? `شيك ${filters.cheque.trim()}` : "",
    filters.invoice.trim() ? `فاتورة ${filters.invoice.trim()}` : "",
  ].filter(Boolean).join(" · ");
  // تاجر آخر أو فلتر آخر: تعود القائمة إلى أولها على الموبايل.
  const ledgerView = JSON.stringify([data?.supplierName ?? "", filters]);
  const shown = data ? filterLedger(data.entries, filters) : [];
  const shownTotal = shown.reduce((sum, entry) => sum + entry.amount, 0);

  return (
    <section className={withKeyboard ? "new-customer sales-review purchases has-keyboard" : "new-customer sales-review purchases"} dir="rtl" aria-label="رصيد التاجر">
      <ScreenHeader title="رصيد التاجر" onBack={onBack} />
      <div className="purchases-body" style={{ position: "relative" }}>
        <FloatingFilters
          className="purchase-filters"
          active={filtering}
          summary={ledgerSummary}
          resetKey={ledgerView}
          onSubmit={() => void load(supplier)}
          main={<SupplierField value={supplier} suppliers={suppliers} onChange={(value) => { setSupplier(value); if (exactSupplier(suppliers, value) === value) void load(value); }} />}
        >
          <label className="purchase-field">من<DateInput value={filters.from} onChange={(event) => change({ from: event.target.value })} /></label>
          <label className="purchase-field">إلى<DateInput value={filters.to} onChange={(event) => change({ to: event.target.value })} /></label>
          <label className="purchase-field">نوع القيد
            <select value={filters.kind} onChange={(event) => change({ kind: event.target.value as LedgerKind })}>
              <option value="">الكل</option>
              <option value="invoices">فواتير</option>
              <option value="returns">مرتجعات</option>
              <option value="payments">دفعات</option>
              <option value="opening">رصيد افتتاحي</option>
            </select>
          </label>
          <label className="purchase-field">طريقة الدفع
            <select value={filters.method ?? ""} onChange={(event) => {
              const method = event.target.value as LedgerMethod;
              change({ method, cheque: method === "Cash" ? "" : filters.cheque });
            }}>
              <option value="">الكل</option>
              <option value="Cash">نقدي</option>
              <option value="Cheque">شيكات</option>
              <option value="ExternalCheque">شيكات خارجية</option>
            </select>
          </label>
          {filters.method === "Cheque" || filters.method === "ExternalCheque" ? (
            <label className="purchase-field">رقم الشيك
              <input value={filters.cheque ?? ""} inputMode="numeric" placeholder="فارغ = كل الشيكات" onChange={(event) => change({ cheque: event.target.value })} />
            </label>
          ) : null}
          <label className="purchase-field">رقم الفاتورة
            <input value={filters.invoice} inputMode="numeric" placeholder="رقمنا أو رقم التاجر" onChange={(event) => change({ invoice: event.target.value })} />
          </label>
          <div className="purchase-filter-tools floating-wide">
            <button type="submit"><Search aria-hidden="true" />عرض</button>
            <button type="button" disabled={!filtering} onClick={() => setFilters(EMPTY_LEDGER_FILTERS)}><X aria-hidden="true" />مسح الفلاتر</button>
          </div>
        </FloatingFilters>
        {suppliers.length === 0 ? <p className="purchase-empty">لا يوجد تجار بعد. يظهر التاجر هنا بعد أول فاتورة له.</p> : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {notice ? <p className="purchase-status is-approved" role="status"><CircleCheck aria-hidden="true" />{notice}</p> : null}
        {loading ? <Waiting variant={data ? "overlay" : "block"} label="جاري تحميل الرصيد…" /> : null}
        {data ? (
          <>
            <div className="purchase-balance">
              <span>{data.supplierName}</span>
              <strong>الرصيد {money(data.balance)}</strong>
              {filtering ? <small className="purchase-balance-shown">المعروض: {shown.length} من {data.entries.length} قيد · مجموعه {money(shownTotal)}</small> : null}
              {data.pending.length > 0 ? <small>بانتظار الإرسال من هذا الجهاز: {money(data.pendingTotal)}</small> : null}
            </div>
            <div className="purchase-lines purchase-list">
              {data.entries.length === 0 ? <p className="purchase-empty">لا توجد قيود لهذا التاجر.</p> : shown.length === 0 ? <p className="purchase-empty">لا توجد قيود بهذه الشروط.</p> : (
                <table>
                  <thead>
                    <tr>
                      <th>التاريخ</th>
                      <th>البيان</th>
                      <th>فاتورة التاجر</th>
                      <th>الفرع</th>
                      <th>بواسطة</th>
                      <th>المبلغ</th>
                      <th>الرصيد</th>
                      <th aria-label="إجراءات" />
                    </tr>
                  </thead>
                  <tbody>
                    {shown.map((entry) => (
                      <tr key={entry.entryId} className={[ledgerInvoice(entry) ? "is-clickable" : "", entry.returnInvoiceId ? "is-return" : ""].filter(Boolean).join(" ") || undefined} onClick={() => { const id = ledgerInvoice(entry); if (id) onOpen(id, data.supplierName); }}>
                        <td>{formatDate(entry.entryDate)} {timeOf(entry.createdAt)}</td>
                        <td>
                          {ledgerLabel(entry)}
                          {entry.payment ? <small className="ledger-payment-detail">{paymentDetail(entry.payment, entry.entryType)}</small> : null}
                          {!entry.payment && entry.notes ? <small className="ledger-payment-detail">{entry.notes}</small> : null}
                        </td>
                        <td>{entry.supplierInvoiceNumber ?? "—"}</td>
                        <td>{entry.branchName ?? "—"}</td>
                        <td>{entry.createdByName ?? "—"}</td>
                        <td className={entry.amount < 0 ? "is-negative" : undefined}>{money(entry.amount)}</td>
                        <td>{money(entry.balance)}</td>
                        <td className="ledger-row-actions" onClick={(event) => event.stopPropagation()}>
                          <button type="button" className="ledger-row-button" onClick={() => setShownEntry(entry)}>
                            <Eye aria-hidden="true" />عرض القيد
                          </button>
                          {entry.payment && entry.payment.method !== "Cash" && entry.payment.method !== "Prepaid" ? (
                            <ChequeImageButton
                              label={entry.payment.hasImage ? "تعديل الصورة" : "إضافة صورة"}
                              disabled={imageBusy === entry.payment.paymentId}
                              onPicked={(image) => void saveImage(entry, image)}
                              onError={setError}
                            />
                          ) : null}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              )}
            </div>
            {shownEntry ? (
              <LedgerEntryDialog
                entry={shownEntry}
                client={payments}
                imageVersion={imageVersion}
                busy={!!shownEntry.payment && imageBusy === shownEntry.payment.paymentId}
                onImage={(image) => void saveImage(shownEntry, image)}
                onError={setError}
                onOpenInvoice={ledgerInvoice(shownEntry) ? () => { const id = ledgerInvoice(shownEntry)!; setShownEntry(null); onOpen(id, data.supplierName); } : undefined}
                onClose={() => setShownEntry(null)}
              />
            ) : null}
            <p className="purchase-hint">القيود الأحدث أولاً. الرصيد = الفواتير المثبّتة − الدفعات، للدفتر كاملاً مهما كانت الفلاتر. فلتر رقم الفاتورة يُظهر الفاتورة ومرتجعاتها والدفعات التي غطّتها.</p>
          </>
        ) : null}
      </div>
      {desktopKeyboard ? <KeyboardToggle /> : null}
      {withKeyboard ? <FullKeyboard onEnter={() => void load(supplier)} /> : null}
    </section>
  );
}
