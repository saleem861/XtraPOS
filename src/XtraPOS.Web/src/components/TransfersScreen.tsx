import { ArrowLeftRight, CalendarDays, CheckCheck, CircleCheck, CirclePlus, Eye, FileSpreadsheet, Inbox, PackageCheck, Pencil, Printer, ReceiptText, RefreshCw, RotateCcw, Save, Search, SlidersHorizontal, Trash2, X } from "lucide-react";
import { ScanWrap } from "./ScanButton";
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from "react";
import { parseAmount } from "../api/purchases";
import {
  differenceText,
  draftLinesFrom,
  pointText,
  quantityError,
  receiveDifference,
  receivedError,
  statusText,
  totalQuantity,
  TransferOfflineError,
  type TransferBranch,
  type TransferClient,
  type TransferDetail,
  type TransferDraftBackup,
  type TransferDraftLine,
  type TransferFilters,
  type TransferItemInfo,
  type TransferPoint,
  type TransferSummary,
} from "../api/transfers";
import { OFFLINE_RECEIVED_TEXT, transferClientFor } from "../offline/offlineTransfers";
import { formatDate, formatDateTime, formatTime } from "../dateFormat";
import { distinctBranches } from "../distinct";
import { openPrintHtml } from "../inventory/followUpPrint";
import { queueTransferSend, readTransferOutbox, startTransferOutbox, subscribeTransferOutbox } from "../inventory/transferOutbox";
import { buildTransferHtml } from "../inventory/transferPrint";
import {
  AUTOSAVE_RETRY_MS,
  autosaveText,
  clearDraftBackup,
  readDraftBackup,
  TRANSFER_BACKUP_KEY,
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
import { PosPadCard } from "./PosNumberPad";
import { PurchaseItemSearch } from "./PurchaseItemSearch";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./purchases.css";

type View = { kind: "menu" } | { kind: "edit"; transferId: string | null; back: View; nonce?: number; restore?: TransferDraftBackup } | { kind: "browse" };

const qty = (value: number | null | undefined) =>
  value === null || value === undefined ? "—" : value.toLocaleString("en-US", { maximumFractionDigits: 4 });

function message(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback;
}

function isoDay(date: Date): string {
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, "0")}-${String(date.getDate()).padStart(2, "0")}`;
}

function today(): string {
  return isoDay(new Date());
}

const STATUS_FILTER_TEXT: Record<string, string> = { Draft: "مسودة", InTransit: "بانتظار الاستلام", Received: "مثبتة / مستلمة" };
/** «2026-12-17» ← «17/12» لسطر ملخّص الفلاتر على الموبايل. */
function shortDay(value: string): string {
  const [, month, day] = value.split("-");
  return day && month ? `${day}/${month}` : "…";
}

function statusFilterText(status: string): string {
  return STATUS_FILTER_TEXT[status] ?? status;
}

function weekAgo(): string {
  const date = new Date();
  date.setDate(date.getDate() - 6);
  return isoDay(date);
}

/** الأرقام العربية الهندية تُقرأ لاتينية، فتطابق رقم الصنف المخزَّن. */
function latinDigits(text: string): string {
  return text.replace(/[٠-٩]/g, (digit) => String(digit.charCodeAt(0) - 0x0660)).replace(/[۰-۹]/g, (digit) => String(digit.charCodeAt(0) - 0x06f0));
}

function desktopKeyboardAvailable(): boolean {
  return typeof window.matchMedia === "function" && window.matchMedia("(pointer: fine) and (hover: hover)").matches;
}

/** «تحويل بضاعة»: بطاقتان، تحويل جديد واستعراض التحويلات. */
/** البطاقة الداخلية التي تُفتح مباشرة (من «اختصارات» الرئيسية). */
export type TransfersStart = "menu" | "new" | "browse";

export function TransfersScreen({ session, userName = "", start = "menu", onBack }: { session: DeviceSession; userName?: string; start?: TransfersStart; onBack: () => void }) {
  // الحاسوب التابع: الفروع والأصناف وآخر قائمة من المحفوظ دون اتصال، وتأكيد الاستلام في الطابور (offlineTransfers.ts).
  const client = useMemo(() => transferClientFor(session), [session]);
  // فلاتر الاستعراض ونتيجته تبقى عند فتح تحويل، فيرجع «رجوع» إلى نفس القائمة لا إلى الافتراضي.
  const browseState = useRef<BrowserState | null>(null);
  const [view, setView] = useState<View>(() => start === "new"
    ? { kind: "edit", transferId: null, back: { kind: "menu" }, nonce: Date.now() }
    : start === "browse" ? { kind: "browse" } : { kind: "menu" });
  // نسخة على هذا الجهاز من تحويل لم يكتمل حفظه (انقطاع كهرباء أو مركز غير متاح): تُعرض للاستعادة.
  const [backup, setBackup] = useState<DraftBackup<TransferDraftBackup> | null>(() => readDraftBackup<TransferDraftBackup>(TRANSFER_BACKUP_KEY));
  useEffect(() => {
    if (view.kind === "menu") setBackup(readDraftBackup<TransferDraftBackup>(TRANSFER_BACKUP_KEY));
  }, [view]);
  // تحويلات ثُبّتت دون اتصال: تُثبَّت في الخلفية عند عودته، ولو خرج المستخدم من الشاشة.
  const [outboxCount, setOutboxCount] = useState(() => readTransferOutbox().length);
  useEffect(() => {
    startTransferOutbox(client);
    return subscribeTransferOutbox(() => {
      setOutboxCount(readTransferOutbox().length);
      setBackup(readDraftBackup<TransferDraftBackup>(TRANSFER_BACKUP_KEY));
    });
  }, [client]);

  if (view.kind === "edit") {
    return (
      <TransferEditor
        key={view.transferId ?? `new-${view.nonce}`}
        client={client}
        companyName={session.businessName}
        background={!!session.follower}
        userName={userName}
        transferId={view.transferId}
        restore={view.restore ?? null}
        onBack={() => setView(view.back)}
      />
    );
  }

  if (view.kind === "browse") {
    return (
      <TransferBrowser
        client={client}
        saved={browseState.current}
        onState={(state) => { browseState.current = state; }}
        onOpen={(transferId) => {
          if (browseState.current) browseState.current = { ...browseState.current, openedId: transferId };
          setView({ kind: "edit", transferId, back: view });
        }}
        onBack={() => { browseState.current = null; setView({ kind: "menu" }); }}
      />
    );
  }

  return (
    <section className="card home-menu purchases" dir="rtl" aria-label="تحويل بضاعة">
      <ScreenHeader title="تحويل بضاعة" onBack={onBack} />
      {backup ? (
        <div className="draft-restore" role="alert">
          <span>
            تحويل لم يكتمل حفظه على الخادم{backup.data.transferNumber ? ` (رقم ${backup.data.transferNumber})` : ""}: {backup.data.lines.length} صنف، آخر تعديل {formatTime(backup.savedAt)}.
          </span>
          <button type="button" className="primary-button" onClick={() => setView({ kind: "edit", transferId: backup.data.transferId, back: { kind: "menu" }, nonce: Date.now(), restore: backup.data })}>استعادة</button>
          <button type="button" onClick={() => { clearDraftBackup(TRANSFER_BACKUP_KEY); setBackup(null); }}>تجاهل</button>
        </div>
      ) : null}
      {outboxCount > 0 ? (
        <p className="draft-autosave" role="status" aria-label="تحويلات بانتظار الاتصال">
          {outboxCount === 1 ? "تحويل واحد" : `${outboxCount} تحويلات`} بانتظار عودة الاتصال: تُثبَّت وتُرحَّل تلقائياً.
        </p>
      ) : null}
      <div className="home-nav">
        <button className="home-nav-card" type="button" data-screen="transfers.new" onClick={() => setView({ kind: "edit", transferId: null, back: { kind: "menu" }, nonce: Date.now() })}>
          <span className="home-nav-icon" aria-hidden="true"><ArrowLeftRight /></span>
          <span><strong>تحويل بضاعة</strong><small>تحويل أصناف من فرع إلى فرع أو مستودع</small></span>
        </button>
        <button className="home-nav-card" type="button" data-screen="transfers.browse" onClick={() => setView({ kind: "browse" })}>
          <span className="home-nav-icon" aria-hidden="true"><ReceiptText /></span>
          <span><strong>استعراض</strong><small>التحويلات، والواردة بانتظار الاستلام</small></span>
        </button>
      </div>
    </section>
  );
}

// ---------------------------------------------------------------------------
// شاشة التحويل
// ---------------------------------------------------------------------------

type Confirm = "send" | "unsend" | "delete" | "leave" | "receive" | null;

/** الخانات بترتيب Enter: من ← إلى ← الملاحظات ← رقم الصنف. */
const ENTRY_STEP = 4;

function focusStep(step: number) {
  const field = document.querySelector<HTMLInputElement | HTMLSelectElement>(`[data-step="${step}"]`);
  if (!field) return;
  field.focus();
  if (field instanceof HTMLInputElement) field.select();
}

function focusPoint() {
  document.querySelector<HTMLSelectElement>("#transfer-point")?.focus();
}

function focusLine(key: string, field: "quantity" | "received"): boolean {
  const input = document.querySelector<HTMLInputElement>(`[data-line="${key}"][data-field="${field}"]`);
  if (!input) return false;
  input.focus();
  input.select();
  return document.activeElement === input;
}

interface LiveQuantity {
  from: number | null;
  to: number | null;
}

function TransferEditor({ client, companyName, userName, transferId, restore, background = false, onBack }: {
  client: TransferClient;
  /** الحاسوب التابع: التحويل المثبّت دون اتصال يُرفع في الخلفية (طابور الجهاز). */
  background?: boolean;
  companyName: string;
  userName: string;
  transferId: string | null;
  restore: TransferDraftBackup | null;
  onBack: () => void;
}) {
  const [branches, setBranches] = useState<TransferBranch[]>([]);
  const [points, setPoints] = useState<TransferPoint[]>([]);
  const [requireReceipt, setRequireReceipt] = useState(false);
  const [detail, setDetail] = useState<TransferDetail | null>(null);
  const [fromBranch, setFromBranch] = useState("");
  const [toBranch, setToBranch] = useState("");
  const [toPos, setToPos] = useState("");
  const [notes, setNotes] = useState("");
  const [lines, setLines] = useState<TransferDraftLine[]>([]);
  const [live, setLive] = useState<Record<string, LiveQuantity>>({});
  const [dirty, setDirty] = useState(false);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState("");
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [confirm, setConfirm] = useState<Confirm>(null);
  const [entry, setEntry] = useState("");
  const [choices, setChoices] = useState<TransferItemInfo[] | null>(null);
  const [searchOpen, setSearchOpen] = useState(false);
  const [preview, setPreview] = useState<string | null>(null);
  const [highlight, setHighlight] = useState<string | null>(null);
  const [keyboardVisible] = useFullKeyboardVisible();
  const desktopKeyboard = desktopKeyboardAvailable();
  const entryRef = useRef<HTMLInputElement>(null);
  const pendingFocus = useRef<{ key: string; field: "quantity" | "received" } | null>(null);

  const header = detail?.transfer ?? null;
  const status = header?.status ?? "Draft";
  // تثبيت بانتظار الاتصال: التحويل مقفل على هذا الجهاز حتى يُثبَّت على المركز.
  const [pendingSend, setPendingSend] = useState<string | null>(() => (transferId ? readTransferOutbox().find((entry) => entry.transferId === transferId)?.id ?? null : null));
  const editable = status === "Draft" && !pendingSend;
  const receiving = header?.canReceive === true;
  const showReceived = header?.requiresReceipt === true && status !== "Draft";

  // الحفظ التلقائي: كل تعديل يزيد revision؛ الحفظ ينجح «كاملاً» إن لم يتغير شيء أثناءه.
  const [revision, setRevision] = useState(0);
  const revisionRef = useRef(0);
  const [retryTick, setRetryTick] = useState(0);
  const [autosave, setAutosave] = useState<AutosaveState>({ kind: "idle" });
  const queue = useSerialQueue();
  // معرّف التحويل على الخادم يُقرأ لحظة تنفيذ الحفظ، فحفظان متتاليان لتحويل جديد لا ينشئان تحويلين.
  const transferIdRef = useRef<string | null>(transferId);
  const mounted = useRef(true);
  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);

  // كمية المستلِم قبل التثبيت: تُطلب بالخلفية بعد إدخال الصنف (طلب واحد لكل دفعة أصناف)، فلا تؤخر الإدخال.
  const requestedTo = useRef(new Set<string>());
  const [toRetry, setToRetry] = useState(0);
  const toBranchRef = useRef("");
  toBranchRef.current = toBranch;
  useEffect(() => {
    if (!toBranch || detail?.transfer && detail.transfer.status !== "Draft") return;
    const missing = lines
      .filter((line) => live[line.itemId]?.to == null && !requestedTo.current.has(`${toBranch}:${line.itemId}`))
      .map((line) => line.itemId);
    if (missing.length === 0) return;
    const timer = window.setTimeout(() => {
      const branch = toBranch;
      const ids = missing.filter((itemId) => !requestedTo.current.has(`${branch}:${itemId}`));
      if (ids.length === 0) return;
      ids.forEach((itemId) => requestedTo.current.add(`${branch}:${itemId}`));
      client.quantities(branch, ids)
        .then((result) => {
          if (!mounted.current || toBranchRef.current !== branch) return;
          setLive((current) => {
            const next = { ...current };
            for (const itemId of ids) {
              const value = result.quantities?.[itemId];
              if (value === undefined) continue;
              next[itemId] = { from: current[itemId]?.from ?? null, to: value };
            }
            return next;
          });
        })
        .catch(() => {
          // انقطاع الشبكة: لا رسالة ولا توقف؛ العمود يبقى «—» ويُعاد الطلب بهدوء بعد قليل.
          ids.forEach((itemId) => requestedTo.current.delete(`${branch}:${itemId}`));
          window.setTimeout(() => { if (mounted.current) setToRetry((value) => value + 1); }, 15000);
        });
    }, 150);
    return () => window.clearTimeout(timer);
  }, [client, detail, lines, live, toBranch, toRetry]);

  const applyRestore = useCallback((data: TransferDraftBackup) => {
    setFromBranch(data.fromBranchId);
    setToBranch(data.toBranchId);
    setToPos(data.toPosNumber != null ? String(data.toPosNumber) : "");
    setNotes(data.notes);
    setLines(data.lines);
    setDirty(true);
    revisionRef.current += 1;
    setRevision(revisionRef.current);
  }, []);

  const fill = useCallback((loaded: TransferDetail) => {
    transferIdRef.current = loaded.transfer.transferId;
    setDetail(loaded);
    setFromBranch(loaded.transfer.fromBranchId);
    setToBranch(loaded.transfer.toBranchId);
    setToPos(loaded.transfer.toPosNumber != null ? String(loaded.transfer.toPosNumber) : "");
    setNotes(loaded.transfer.notes ?? "");
    setLines(draftLinesFrom(loaded));
    setLive(Object.fromEntries(loaded.lines.map((line) => [line.itemId, { from: line.fromQuantity, to: line.toQuantity }])));
    setDirty(false);
  }, []);

  useEffect(() => {
    let alive = true;
    setLoading(true);
    Promise.all([client.setup(), transferId ? client.get(transferId) : Promise.resolve(null)])
      .then(([setup, loaded]) => {
        if (!alive) return;
        setBranches(distinctBranches(setup.branches, (branch) => branch.branchName, (branch) => branch.isCurrent));
        setRequireReceipt(setup.requireReceipt);
        setPoints(setup.points ?? []);
        if (loaded) fill(loaded);
        else setFromBranch(setup.currentBranchId);
        if (restore && (!loaded || loaded.transfer.status === "Draft")) applyRestore(restore);
        else if (restore) clearDraftBackup(TRANSFER_BACKUP_KEY);
      })
      .catch((cause) => { if (alive) setError(message(cause, "تعذر تجهيز التحويل.")); })
      .finally(() => {
        if (!alive) return;
        setLoading(false);
        window.setTimeout(() => focusStep(transferId ? ENTRY_STEP : 2), 0);
      });
    return () => { alive = false; };
  }, [client, fill, applyRestore, transferId, restore]);

  const applyPendingFocus = useCallback(() => {
    const wanted = pendingFocus.current;
    if (wanted && focusLine(wanted.key, wanted.field)) pendingFocus.current = null;
  }, []);

  function requestLineFocus(key: string, field: "quantity" | "received") {
    pendingFocus.current = { key, field };
    applyPendingFocus();
    for (const delay of [0, 40, 120, 300]) window.setTimeout(applyPendingFocus, delay);
  }

  useEffect(() => {
    applyPendingFocus();
  }, [lines, searchOpen, choices, applyPendingFocus]);

  const total = totalQuantity(lines);
  const firstError = lines.map((line) => quantityError(line)).find(Boolean) ?? "";
  const branchName = (id: string) => branches.find((branch) => branch.branchId === id)?.branchName ?? "";
  // نقطة الاستلام: تلزم حين يكون تأكيد الاستلام مفعّلاً، ولا يستلم التحويل غيرها (قرار المالك 17 ديسمبر 2026).
  const receiptOn = header && status !== "Draft" ? header.requiresReceipt : requireReceipt;
  const toPoints = points.filter((point) => point.branchId === toBranch);
  const toPosNumber = toPos ? Number(toPos) : null;
  const chosenPoint = toPoints.find((point) => point.posNumber === toPosNumber);
  const toPointName = chosenPoint ? pointText(chosenPoint.posNumber, chosenPoint.posName) : pointText(header?.toPosNumber, header?.toPosName);

  function touch() {
    setDirty(true);
    setInfo("");
    revisionRef.current += 1;
    setRevision(revisionRef.current);
  }

  function request() {
    return {
      fromBranchId: fromBranch,
      toBranchId: toBranch,
      toPosNumber,
      notes,
      lines: lines.map((line) => ({ itemId: line.itemId, quantity: parseAmount(line.quantity) ?? 0 })),
    };
  }

  // نسخة فورية على هذا الجهاز مع كل تعديل (لا تنتظر الشبكة)، وتُمسح حين يكتمل الحفظ على الخادم.
  useEffect(() => {
    if (!dirty || !editable || loading) return;
    writeDraftBackup<TransferDraftBackup>(TRANSFER_BACKUP_KEY, {
      transferId: transferIdRef.current,
      transferNumber: header?.transferNumber ?? null,
      fromBranchId: fromBranch,
      toBranchId: toBranch,
      toPosNumber,
      notes,
      lines,
    });
  }, [dirty, editable, loading, header, fromBranch, toBranch, toPosNumber, notes, lines]);

  // الحفظ التلقائي على الخادم بعد توقف الكتابة لحظات: في الخلفية، بلا شاشة انتظار. لا يحجز رقماً لتحويل بلا أصناف.
  const canAutosave = dirty && editable && !loading && !!fromBranch && !!toBranch && fromBranch !== toBranch && lines.length > 0 && !firstError;
  useAutosaveTimer(revision * 1000 + retryTick, canAutosave, () => void autoSave());

  function autoSave(): Promise<TransferDetail | null> {
    const body = request();
    const startedAt = revisionRef.current;
    return queue(async () => {
      if (!mounted.current) return null;
      setAutosave({ kind: "saving" });
      try {
        const saved = await client.save({ ...body, transferId: transferIdRef.current });
        transferIdRef.current = saved.transfer.transferId;
        if (!mounted.current) return saved;
        // الرأس فقط: الأسطر في النموذج تبقى كما يكتبها المستخدم.
        setDetail(saved);
        if (revisionRef.current === startedAt) {
          setDirty(false);
          clearDraftBackup(TRANSFER_BACKUP_KEY);
        }
        setAutosave({ kind: "saved", at: new Date() });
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

  function updateLine(key: string, patch: Partial<TransferDraftLine>) {
    setLines((current) => current.map((line) => (line.key === key ? { ...line, ...patch } : line)));
    // الكمية المستلمة لا تُحفظ إلا بتأكيد الاستلام، فلا تجعل التحويل «غير محفوظ».
    if (Object.keys(patch).some((field) => field !== "received")) touch();
  }

  function needBranches(): boolean {
    if (!fromBranch) { setError("اختر الفرع المرسِل."); focusStep(1); return false; }
    if (!toBranch) { setError("اختر الفرع المستلِم."); focusStep(2); return false; }
    if (fromBranch === toBranch) { setError("الفرع المرسِل والمستلِم لا يكونان الفرع نفسه."); focusStep(2); return false; }
    return true;
  }

  function addItem(item: TransferItemInfo) {
    setChoices(null);
    setSearchOpen(false);
    setEntry("");
    if (!item.valid) {
      setError(`وحدات الصنف ${item.itemNumber} غير صالحة. صحّحها أولاً.`);
      return;
    }
    const existing = lines.find((line) => line.itemId === item.itemId);
    if (existing) {
      setError(`الصنف ${item.itemNumber} موجود في التحويل. عدّل كميته.`);
      setHighlight(existing.key);
      requestLineFocus(existing.key, "quantity");
      return;
    }
    setError("");
    const key = `new-${item.itemId}-${Date.now()}`;
    setLines((current) => [...current, {
      key,
      itemId: item.itemId,
      itemNumber: item.itemNumber,
      itemName: item.itemName,
      unitsPerItem: item.unitsPerItem,
      ownerItemNumber: item.ownerItemNumber,
      quantity: "1",
      received: "1",
    }]);
    setLive((current) => ({ ...current, [item.itemId]: { from: item.onHand, to: current[item.itemId]?.to ?? null } }));
    setHighlight(key);
    touch();
    requestLineFocus(key, "quantity");
  }

  async function addByEntry() {
    const text = latinDigits(entry.trim());
    if (!text || !editable) return;
    if (!needBranches()) return;
    setBusy("search");
    setError("");
    try {
      // خانة رقم الصنف مطابقة تامة لرقمه فقط. البحث بالاسم من «بحث عن صنف».
      const found = await client.items(text, fromBranch);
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

  /** Enter: الرأس خانة بعد خانة، رقم الصنف يضيف، الكمية تعود لرقم الصنف، والمستلمة تنتقل للسطر التالي. */
  function enterFrom(target: Element | null) {
    if (!(target instanceof HTMLElement)) { focusStep(ENTRY_STEP); return; }
    if (target === entryRef.current) { void addByEntry(); return; }
    const line = target.dataset.line;
    const field = target.dataset.field;
    if (line && field === "received") {
      const index = lines.findIndex((candidate) => candidate.key === line);
      const next = lines[index + 1];
      if (next) focusLine(next.key, "received");
      return;
    }
    if (line) { focusStep(ENTRY_STEP); return; }
    const step = Number(target.dataset.step);
    if (step > 0 && step < ENTRY_STEP) { focusStep(step + 1); return; }
    focusStep(ENTRY_STEP);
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

  async function save(quiet = false): Promise<TransferDetail | null> {
    setError("");
    setInfo("");
    if (!needBranches()) return null;
    if (firstError) { setError(firstError); return null; }
    const body = request();
    setBusy("save");
    try {
      const saved = await queue(() => client.save({ ...body, transferId: transferIdRef.current }));
      fill(saved);
      clearDraftBackup(TRANSFER_BACKUP_KEY);
      setAutosave({ kind: "idle" });
      if (!quiet) setInfo("تم الحفظ.");
      return saved;
    } catch (cause) {
      setError(message(cause, "تعذر حفظ التحويل."));
      return null;
    } finally {
      setBusy("");
    }
  }

  function openSend() {
    setError("");
    if (requireReceipt && !toPos) {
      setError("اختر نقطة الاستلام في الفرع المستلِم: لا يستلم التحويل إلا هي.");
      focusPoint();
      return;
    }
    setConfirm("send");
  }

  function sentText(result: TransferDetail) {
    return result.transfer.status === "InTransit"
      ? `ثُبّت التحويل: خُصمت الكميات من ${result.transfer.fromBranchName}، وتُضاف إلى ${result.transfer.toBranchName} عند تأكيد الاستلام.`
      : `ثُبّت التحويل: خُصمت الكميات من ${result.transfer.fromBranchName} وأُضيفت إلى ${result.transfer.toBranchName}.`;
  }

  async function sendTransfer() {
    setConfirm(null);
    setError("");
    setInfo("");
    if (!needBranches()) return;
    if (firstError) { setError(firstError); return; }
    const body = request();
    const backupData: TransferDraftBackup = {
      transferId: transferIdRef.current,
      transferNumber: header?.transferNumber ?? null,
      fromBranchId: fromBranch,
      toBranchId: toBranch,
      toPosNumber,
      notes,
      lines,
    };
    setBusy("send");
    try {
      let saved = detail;
      if (dirty || !saved) {
        saved = await queue(() => client.save({ ...body, transferId: transferIdRef.current }));
        transferIdRef.current = saved.transfer.transferId;
        fill(saved);
      }
      const sentId = saved.transfer.transferId;
      const result = await queue(() => client.sendTransfer(sentId));
      fill(result);
      clearDraftBackup(TRANSFER_BACKUP_KEY);
      setAutosave({ kind: "idle" });
      setInfo(sentText(result));
    } catch (cause) {
      if (cause instanceof TransferOfflineError) {
        // لا اتصال: لا توقف. يُحفظ على هذا الجهاز ويُثبَّت ويُرحَّل تلقائياً عند عودة الاتصال.
        const id = queueTransferSend(client, transferIdRef.current, { ...body, transferId: transferIdRef.current }, { ...backupData, transferId: transferIdRef.current }, { background });
        setPendingSend(id);
        // رقم التحويل الذي اختاره الجهاز: يُرفع به، فتعديل لاحق أو إعادة تثبيت لا تُنشئ تحويلاً ثانياً.
        transferIdRef.current = readTransferOutbox().find((entry) => entry.id === id)?.transferId ?? transferIdRef.current;
        setDirty(false);
        clearDraftBackup(TRANSFER_BACKUP_KEY);
        setAutosave({ kind: "idle" });
        setInfo(background
          ? "لا اتصال بالمركز الآن: حُفظ التحويل على هذا الجهاز، ويُثبَّت تلقائياً فور عودة الاتصال ولو أُغلق البرنامج. «كان وصار» تُحسب عند وصوله للمركز. تابع عملك."
          : "لا اتصال بالمركز الآن: حُفظ التحويل على هذا الجهاز، وسيُثبَّت ويُرحَّل تلقائياً عند عودة الاتصال. تابع عملك.");
      } else {
        setError(message(cause, "تعذر تثبيت التحويل."));
      }
    } finally {
      setBusy("");
    }
  }

  useEffect(() => {
    if (!pendingSend) return;
    return subscribeTransferOutbox((event) => {
      if (!mounted.current || event.kind === "changed" || event.id !== pendingSend) return;
      setPendingSend(null);
      if (event.kind === "sent") {
        fill(event.detail);
        clearDraftBackup(TRANSFER_BACKUP_KEY);
        setError("");
        setInfo(sentText(event.detail));
      } else {
        if (event.transferId !== undefined) transferIdRef.current = event.transferId;
        setDirty(true);
        setInfo("");
        setError(`${event.message} لم يُثبَّت التحويل؛ عدّله أو ثبّته مرة أخرى.`);
      }
    });
  }, [pendingSend, fill]);

  async function receive() {
    setConfirm(null);
    if (!header) return;
    const problem = lines.map((line) => receivedError(line)).find(Boolean);
    if (problem) { setError(problem); return; }
    setBusy("receive");
    setError("");
    try {
      const result = await client.receive(header.transferId, lines.map((line) => ({ lineId: line.key, receivedQuantity: parseAmount(line.received) ?? 0 })));
      fill(result);
      setInfo(result.transfer.statusText === OFFLINE_RECEIVED_TEXT
        ? "لا اتصال بالمركز: حُفظ تأكيد الاستلام على هذا الجهاز، ويُرسل للمركز وتُضاف الكميات تلقائياً عند عودة الاتصال."
        : result.transfer.hasDifference
          ? "تم الاستلام وأُضيف ما وصل فعلاً. سُجّل الفرق بين المرسَل والمستلَم ويراه المدير في الاستعراض."
          : "تم الاستلام وأُضيفت الكميات إلى هذا الفرع.");
    } catch (cause) {
      setError(message(cause, "تعذر تأكيد الاستلام."));
    } finally {
      setBusy("");
    }
  }

  async function unsend() {
    setConfirm(null);
    if (!header) return;
    setBusy("unsend");
    setError("");
    try {
      fill(await queue(() => client.unsend(header.transferId)));
      setInfo("أُلغي التثبيت: عادت الكميات كما كانت في الفرعين، والتحويل مسودة يمكن تعديله.");
    } catch (cause) {
      setError(message(cause, "تعذر إلغاء التثبيت."));
    } finally {
      setBusy("");
    }
  }

  async function remove() {
    setConfirm(null);
    if (!header) { onBack(); return; }
    setBusy("delete");
    try {
      await queue(() => client.remove(header.transferId));
      clearDraftBackup(TRANSFER_BACKUP_KEY);
      onBack();
    } catch (cause) {
      setError(message(cause, "تعذر حذف التحويل."));
      setBusy("");
    }
  }

  async function exportExcel() {
    if (!header) return;
    if (dirty && !(await save(true))) return;
    setBusy("export");
    try {
      const { blob, fileName } = await client.exportExcel(header.transferId);
      const link = document.createElement("a");
      link.href = URL.createObjectURL(blob);
      link.download = fileName;
      link.click();
      URL.revokeObjectURL(link.href);
    } catch (cause) {
      setError(message(cause, "تعذر تصدير التحويل."));
    } finally {
      setBusy("");
    }
  }

  function printDocument(format: "a4" | "receipt", withButton: boolean) {
    return buildTransferHtml({
      companyName,
      transferNumber: header?.transferNumber ?? null,
      fromBranchName: branchName(fromBranch) || header?.fromBranchName || "",
      toBranchName: branchName(toBranch) || header?.toBranchName || "",
      createdAt: header?.sentAt ?? header?.createdAt ?? new Date().toISOString(),
      statusText: header ? statusText(header.status, header.requiresReceipt) : "مسودة",
      notes,
      userName: header?.sentByName ?? header?.createdByName ?? userName,
      showReceived,
      lines: lines.map((line) => ({
        itemNumber: line.itemNumber,
        itemName: line.itemName,
        quantity: parseAmount(line.quantity) ?? 0,
        received: showReceived ? parseAmount(line.received) : null,
      })),
    }, format, withButton);
  }

  function print(format: "a4" | "receipt") {
    if (!openPrintHtml(printDocument(format, true))) setError("تعذر فتح نافذة الطباعة. اسمح للمتصفح بفتح النوافذ المنبثقة.");
  }

  function leave() {
    setConfirm(null);
    clearDraftBackup(TRANSFER_BACKUP_KEY);
    onBack();
  }

  /** رجوع: التعديلات تُحفظ أولاً (الحفظ التلقائي)، ولا يُسأل المستخدم إلا إن تعذر حفظها. */
  async function back() {
    if (!dirty) { leave(); return; }
    if (canAutosave) {
      setBusy("save");
      const saved = await autoSave();
      setBusy("");
      if (saved) { onBack(); return; }
    }
    setConfirm("leave");
  }

  const title = header ? `تحويل بضاعة رقم ${header.transferNumber}` : "تحويل بضاعة جديد";
  const actions: { key: string; label: string; icon: typeof Save; disabled?: boolean; tone?: string; run: () => void }[] = [
    { key: "delete", label: "حذف", icon: Trash2, tone: "is-danger", disabled: !header || !editable || header.everSent, run: () => setConfirm("delete") },
    { key: "save", label: "حفظ", icon: Save, disabled: !editable, run: () => void save() },
    editable || pendingSend
      ? { key: "send", label: pendingSend ? "بانتظار الاتصال" : "تثبيت", icon: CircleCheck, tone: "is-success", disabled: lines.length === 0 || !!pendingSend, run: openSend }
      : { key: "unsend", label: "إلغاء التثبيت", icon: RotateCcw, tone: "is-warning", run: () => setConfirm("unsend") },
    { key: "receive", label: "تأكيد الاستلام", icon: PackageCheck, tone: "is-success", disabled: !receiving, run: () => setConfirm("receive") },
    { key: "preview", label: "معاينة", icon: Eye, disabled: lines.length === 0, run: () => setPreview(printDocument("a4", false)) },
    { key: "print", label: "طباعة", icon: Printer, disabled: lines.length === 0, run: () => print("a4") },
    { key: "receipt", label: "طباعة وصل", icon: ReceiptText, disabled: lines.length === 0, run: () => print("receipt") },
    { key: "excel", label: "تصدير Excel", icon: FileSpreadsheet, disabled: !header, run: () => void exportExcel() },
  ];

  return (
    <section className="new-customer purchase-screen transfer-screen" dir="rtl" aria-label={title} data-own-enter="">
      <ScreenHeader title={title} onBack={() => void back()} />
      <div className="pos-desktop-shell purchase-layout">
        <div className="pos-main-workspace purchase-main" style={{ position: "relative" }}>
          {loading ? <Waiting label="جاري تجهيز التحويل…" /> : null}
          {busy && busy !== "search" ? <Waiting variant="overlay" label="يرجى الانتظار…" /> : null}
          <div className="purchase-body">
            <div className="purchase-header is-compact-phone">
              <label className="purchase-field purchase-number">رقم التحويل
                <input value={header ? String(header.transferNumber) : loading ? "…" : "عند الحفظ"} readOnly aria-readonly="true" tabIndex={-1} />
              </label>
              <label className="purchase-field">من
                <select data-step={1} value={fromBranch} disabled={!editable} aria-label="الفرع المرسِل" onKeyDown={onEnterKey} onChange={(event) => { setFromBranch(event.target.value); touch(); }}>
                  <option value="">اختر الفرع</option>
                  {branches.map((branch) => <option key={branch.branchId} value={branch.branchId}>{branch.branchName}{branch.isCurrent ? " (هذا الفرع)" : ""}</option>)}
                </select>
              </label>
              <label className="purchase-field">إلى
                <select data-step={2} value={toBranch} disabled={!editable} aria-label="الفرع المستلِم" onKeyDown={onEnterKey} onChange={(event) => {
                  setToBranch(event.target.value);
                  setToPos("");
                  requestedTo.current.clear();
                  setLive((current) => Object.fromEntries(Object.entries(current).map(([itemId, value]) => [itemId, { from: value.from, to: null }])));
                  touch();
                }}>
                  <option value="">اختر الفرع</option>
                  {branches.filter((branch) => branch.branchId !== fromBranch).map((branch) => <option key={branch.branchId} value={branch.branchId}>{branch.branchName}{branch.isCurrent ? " (هذا الفرع)" : ""}</option>)}
                </select>
              </label>
              {receiptOn || toPos ? (
                <label className="purchase-field">نقطة الاستلام
                  <select id="transfer-point" value={toPos} disabled={!editable || !toBranch} aria-label="نقطة الاستلام" onChange={(event) => { setToPos(event.target.value); touch(); }}>
                    <option value="">{toBranch ? "اختر النقطة" : "اختر الفرع أولاً"}</option>
                    {toPoints.map((point) => <option key={point.posNumber} value={String(point.posNumber)}>{pointText(point.posNumber, point.posName)}</option>)}
                    {toPos && !chosenPoint ? <option value={toPos}>{toPointName || `نقطة ${toPos}`}</option> : null}
                  </select>
                </label>
              ) : null}
              <label className="purchase-field">الوقت
                <input value={header ? formatDateTime(header.sentAt ?? header.createdAt) : formatDateTime(new Date())} readOnly aria-readonly="true" tabIndex={-1} />
              </label>
              <label className="purchase-field purchase-notes">ملاحظات
                <input data-step={3} value={notes} maxLength={1000} disabled={!editable} onKeyDown={onEnterKey} onChange={(event) => { setNotes(event.target.value); touch(); }} />
              </label>
              <div className="purchase-total-box" aria-label="مجموع الكميات">
                <span>المجموع · {lines.length} صنف</span>
                <strong>{qty(total)}</strong>
              </div>
            </div>

            {header ? (
              <div className={editable ? "purchase-status" : "purchase-status is-approved"}>
                {editable ? <Pencil aria-hidden="true" /> : <CheckCheck aria-hidden="true" />}
                <strong>{statusText(header.status, header.requiresReceipt)}</strong>
                {header.sentAt ? <span>ثبّته {header.sentByName ?? "—"} في {formatDateTime(header.sentAt)}</span> : null}
                {header.status === "InTransit" && header.toPosNumber != null ? <span>{header.canReceive ? "هذه النقطة هي نقطة الاستلام." : `يُستلم من نقطة ${pointText(header.toPosNumber, header.toPosName)} فقط.`}</span> : null}
                {header.requiresReceipt && header.receivedAt ? <span>استلمه {header.receivedByName ?? "—"} في {formatDateTime(header.receivedAt)}</span> : null}
                {header.hasDifference ? <span className="purchase-warning">يوجد فرق بين المرسَل والمستلَم</span> : null}
                {header.pendingPostings > 0 ? <span>بعض الكميات لم تصل قاعدة الفرع بعد، وتصلها في أول مزامنة.</span> : null}
                {header.failedMessage ? <span className="purchase-warning">تعذر التطبيق في أحد الفرعين: {header.failedMessage}</span> : null}
              </div>
            ) : requireReceipt ? (
              <p className="purchase-hint">تأكيد الاستلام مفعّل: تُخصم الكميات من المرسِل عند التثبيت، وتُضاف للمستلِم حين تؤكد نقطة الاستلام المختارة وحدها الاستلام.</p>
            ) : null}

            {editable ? (
              <div className="pos-toolbar purchase-toolbar">
                <form className="pos-fast" onSubmit={(event) => { event.preventDefault(); void addByEntry(); }}>
                  <label htmlFor="transfer-entry">رقم الصنف</label>
                  <ScanWrap onScan={(code) => { setEntry(code); setChoices(null); }} then="submit">
                    <input
                      id="transfer-entry"
                      ref={entryRef}
                      data-step={ENTRY_STEP}
                      dir="ltr"
                      autoComplete="off"
                      aria-label="رقم الصنف"
                      value={entry}
                      placeholder="أدخل رقم الصنف..."
                      onKeyDown={onEnterKey}
                      onChange={(event) => { setEntry(event.target.value); setChoices(null); }}
                    />
                  </ScanWrap>
                  <button className="nav-button" type="submit" disabled={!entry.trim() || busy === "search"}><CirclePlus aria-hidden="true" />إضافة</button>
                </form>
                <button className="nav-button" type="button" onClick={() => { if (needBranches()) setSearchOpen(true); }}><Search aria-hidden="true" />بحث عن صنف</button>
              </div>
            ) : null}

            {choices ? (
              <div className="purchase-results" role="listbox" aria-label="نتائج البحث">
                {choices.map((item) => (
                  <button key={item.itemId} type="button" role="option" aria-selected={false} onClick={() => addItem(item)}>
                    <strong>{item.itemNumber}</strong>
                    <span>{item.itemName}</span>
                    <small>الكمية لدى المرسِل {qty(item.onHand)}</small>
                  </button>
                ))}
                <button type="button" className="purchase-results-close" onClick={() => setChoices(null)}><X aria-hidden="true" />إغلاق</button>
              </div>
            ) : null}

            {error ? <p className="form-error" role="alert">{error}</p> : null}
            {info ? <p className="update-result is-ok" role="status">{info}</p> : null}
            {editable && autosave.kind !== "idle" ? (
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
                      {showReceived ? <th>المستلمة</th> : null}
                      {showReceived ? <th>الفرق</th> : null}
                      <th title="كمية المرسِل"><span className="th-long">كمية المرسِل</span><span className="th-short">المرسِل</span></th>
                      <th title="كمية المستلِم قبل التثبيت"><span className="th-long">كمية المستلِم قبل التثبيت</span><span className="th-short">المستلِم قبل</span></th>
                      <th title="كمية المستلِم بعد التثبيت"><span className="th-long">كمية المستلِم بعد التثبيت</span><span className="th-short">المستلِم بعد</span></th>
                      {editable ? <th aria-label="حذف" /> : null}
                    </tr>
                  </thead>
                  <tbody>
                    {lines.map((line, index) => {
                      const saved = detail?.lines.find((candidate) => candidate.lineId === line.key);
                      const now = live[line.itemId];
                      const problem = editable ? quantityError(line) : "";
                      const difference = receiveDifference(line);
                      return (
                        <tr key={line.key} className={line.key === highlight ? "is-highlight" : undefined}>
                          <td>{index + 1}</td>
                          <td className="purchase-item">
                            <strong>{line.itemNumber}</strong>
                            <span>{line.itemName}</span>
                            {line.unitsPerItem !== 1 ? <small>= {qty(line.unitsPerItem)} × {line.ownerItemNumber}</small> : null}
                          </td>
                          <td>
                            {editable ? (
                              <input
                                inputMode="decimal"
                                data-line={line.key}
                                data-field="quantity"
                                aria-label={`كمية ${line.itemNumber}`}
                                value={line.quantity}
                                aria-invalid={problem ? true : undefined}
                                onFocus={(event) => { event.currentTarget.select(); setHighlight(line.key); }}
                                onKeyDown={onEnterKey}
                                onChange={(event) => updateLine(line.key, { quantity: event.target.value, received: event.target.value })}
                              />
                            ) : qty(parseAmount(line.quantity))}
                          </td>
                          {showReceived ? (
                            <td>
                              {receiving ? (
                                <input
                                  inputMode="decimal"
                                  data-line={line.key}
                                  data-field="received"
                                  aria-label={`المستلمة ${line.itemNumber}`}
                                  value={line.received}
                                  onFocus={(event) => { event.currentTarget.select(); setHighlight(line.key); }}
                                  onKeyDown={onEnterKey}
                                  onChange={(event) => updateLine(line.key, { received: event.target.value })}
                                />
                              ) : saved?.receivedQuantity === null || saved?.receivedQuantity === undefined ? "—" : qty(saved.receivedQuantity)}
                            </td>
                          ) : null}
                          {showReceived ? (
                            <td className={difference < 0 ? "is-negative" : undefined}>
                              {receiving || (saved?.receivedQuantity ?? null) !== null ? differenceText(difference) : "—"}
                            </td>
                          ) : null}
                          <td>
                            {saved?.fromBefore != null && saved.fromAfter != null
                              ? <span>{qty(saved.fromBefore)} ← <strong>{qty(saved.fromAfter)}</strong></span>
                              : qty(now?.from ?? null)}
                          </td>
                          <td>{saved?.toBefore != null ? qty(saved.toBefore) : qty(now?.to ?? null)}</td>
                          <td>{saved?.toAfter != null ? <strong>{qty(saved.toAfter)}</strong> : "—"}</td>
                          {editable ? (
                            <td>
                              <button type="button" className="purchase-remove" aria-label={`حذف ${line.itemNumber}`} onClick={() => { setLines((current) => current.filter((candidate) => candidate.key !== line.key)); touch(); }}>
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

          {desktopKeyboard ? <KeyboardToggle lettersOnly /> : null}
          {desktopKeyboard && keyboardVisible && !searchOpen && !confirm && !preview ? <FullKeyboard withPad={false} onEnter={() => pressPad("Enter")} /> : null}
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

      {searchOpen ? (
        <PurchaseItemSearch<TransferItemInfo>
          client={{ items: (search) => client.items(search, fromBranch) }}
          extraTitle="الكمية لدى المرسِل"
          extraValue={(item) => qty(item.onHand)}
          onPick={addItem}
          onClose={() => setSearchOpen(false)}
        />
      ) : null}

      {preview ? (
        <div className="purchase-dialog-backdrop" role="presentation">
          <div className="purchase-dialog purchase-preview" role="dialog" aria-modal="true" aria-label="معاينة التحويل">
            <iframe title="معاينة التحويل" srcDoc={preview} />
            <div className="purchase-dialog-actions">
              <button type="button" className="primary-button" onClick={() => { setPreview(null); print("a4"); }}><Printer aria-hidden="true" />طباعة</button>
              <button type="button" onClick={() => setPreview(null)}>إغلاق</button>
            </div>
          </div>
        </div>
      ) : null}

      {confirm ? (
        <ConfirmDialog
          kind={confirm}
          count={lines.length}
          total={total}
          fromName={branchName(fromBranch) || header?.fromBranchName || "المرسِل"}
          toName={(branchName(toBranch) || header?.toBranchName || "المستلِم") + (toPointName ? ` — ${toPointName}` : "")}
          requireReceipt={header?.status === "Draft" || !header ? requireReceipt : header.requiresReceipt}
          received={header?.status === "Received"}
          onCancel={() => setConfirm(null)}
          onConfirm={() => {
            if (confirm === "send") void sendTransfer();
            else if (confirm === "unsend") void unsend();
            else if (confirm === "delete") void remove();
            else if (confirm === "receive") void receive();
            else leave();
          }}
        />
      ) : null}
    </section>
  );
}

function ConfirmDialog({ kind, count, total, fromName, toName, requireReceipt, received, onCancel, onConfirm }: {
  kind: Exclude<Confirm, null>;
  count: number;
  total: number;
  fromName: string;
  toName: string;
  requireReceipt: boolean;
  received: boolean;
  onCancel: () => void;
  onConfirm: () => void;
}) {
  const text = {
    send: {
      title: "تثبيت التحويل",
      body: requireReceipt
        ? `${count} صنف بمجموع ${qty(total)}. تُخصم الكميات من ${fromName} الآن، وتُضاف إلى ${toName} عند تأكيد الاستلام هناك.`
        : `${count} صنف بمجموع ${qty(total)}. تُخصم الكميات من ${fromName} وتُضاف إلى ${toName} الآن.`,
      action: "تثبيت",
    },
    unsend: {
      title: "إلغاء تثبيت التحويل",
      body: received
        ? `تعود الكميات إلى ${fromName} وتُخصم من ${toName}، ويعود التحويل مسودة يمكن تعديله.`
        : `تعود الكميات إلى ${fromName}، ويعود التحويل مسودة يمكن تعديله.`,
      action: "إلغاء التثبيت",
    },
    receive: {
      title: "تأكيد الاستلام",
      body: `تُضاف الكميات المستلمة فعلاً إلى ${toName}. أي فرق عن المرسَل يُسجَّل عجزاً أو زيادة.`,
      action: "تأكيد الاستلام",
    },
    delete: { title: "حذف التحويل", body: "تُحذف المسودة نهائياً. لا يتغير المخزون.", action: "حذف" },
    leave: { title: "تغييرات غير محفوظة", body: "الخروج بدون حفظ يُضيّع التعديلات.", action: "خروج بدون حفظ" },
  }[kind];
  const positive = kind === "send" || kind === "receive";
  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog" role="dialog" aria-modal="true" aria-label={text.title}>
        <h3>{text.title}</h3>
        <p>{text.body}</p>
        <div className="purchase-dialog-actions">
          <button type="button" className={positive ? "primary-button" : "purchase-delete"} onClick={onConfirm}>{text.action}</button>
          <button type="button" onClick={onCancel}>رجوع</button>
        </div>
      </div>
    </div>
  );
}

// ---------------------------------------------------------------------------
// الاستعراض
// ---------------------------------------------------------------------------

/** ما يلزم لإعادة «استعراض التحويلات» كما تركه المستخدم بعد فتح تحويل والرجوع. */
type BrowserState = {
  filters: TransferFilters;
  incoming: boolean;
  branches: TransferBranch[];
  homeBranchId: string;
  rows: TransferSummary[] | null;
  filtersOpen: boolean;
  openedId?: string;
};

function TransferBrowser({ client, saved = null, onState, onOpen, onBack }: {
  client: TransferClient;
  saved?: BrowserState | null;
  onState?: (state: BrowserState) => void;
  onOpen: (transferId: string) => void;
  onBack: () => void;
}) {
  const [filters, setFilters] = useState<TransferFilters>(() => saved?.filters ?? { from: today(), to: today(), fromBranchId: "", toBranchId: "", status: "" });
  const [incoming, setIncoming] = useState(saved?.incoming ?? false);
  const [branches, setBranches] = useState<TransferBranch[]>(saved?.branches ?? []);
  const [homeBranchId, setHomeBranchId] = useState(saved?.homeBranchId ?? "");
  const [ready, setReady] = useState(saved != null);
  const [rows, setRows] = useState<TransferSummary[] | null>(saved?.rows ?? null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  // على الموبايل تُطوى الفلاتر خلف زر «فلاتر» ليأخذ جدول التحويلات الارتفاع.
  const [filtersOpen, setFiltersOpen] = useState(saved?.filtersOpen ?? false);
  const request = useRef(0);
  const openedRow = useRef<HTMLTableRowElement | null>(null);
  const desktopKeyboard = desktopKeyboardAvailable();
  const [keyboardVisible] = useFullKeyboardVisible();
  const withKeyboard = desktopKeyboard && keyboardVisible;

  useEffect(() => {
    // بعد الرجوع من تحويل: الفروع والفلاتر محفوظة، فلا حاجة لإعادة الإعداد.
    if (saved) return;
    // «إلى» افتراضياً = فرع هذا الجهاز، فلا يُحمَّل الاستعراض قبل معرفته.
    client.setup()
      .then((setup) => {
        setBranches(distinctBranches(setup.branches, (branch) => branch.branchName, (branch) => branch.isCurrent));
        const current = setup.branches.find((branch) => branch.isCurrent)?.branchId ?? "";
        setHomeBranchId(current);
        setFilters((value) => ({ ...value, toBranchId: current }));
      })
      .catch(() => setBranches([]))
      .finally(() => setReady(true));
  }, [client]);

  useEffect(() => {
    if (ready) onState?.({ filters, incoming, branches, homeBranchId, rows, filtersOpen });
  }, [ready, filters, incoming, branches, homeBranchId, rows, filtersOpen, onState]);

  useEffect(() => {
    // يعود المستخدم إلى نفس مكانه في القائمة: سطر التحويل الذي فتحه ظاهر ومحدَّد.
    const row = openedRow.current;
    if (!row) return;
    row.scrollIntoView?.({ block: "nearest" });
    row.focus({ preventScroll: true });
  }, []);

  const load = useCallback(async (current: TransferFilters, onlyIncoming: boolean) => {
    const id = ++request.current;
    setLoading(true);
    setError("");
    try {
      const result = await client.list(current, onlyIncoming);
      if (id === request.current) setRows(result.transfers);
    } catch (cause) {
      if (id === request.current) setError(message(cause, "تعذر تحميل التحويلات."));
    } finally {
      if (id === request.current) setLoading(false);
    }
  }, [client]);

  useEffect(() => {
    if (ready) void load(filters, incoming);
  }, [load, filters, incoming, ready]);

  const change = (patch: Partial<TransferFilters>) => { setIncoming(false); setFilters((current) => ({ ...current, ...patch })); };
  const quantity = (rows ?? []).reduce((sum, row) => sum + row.totalQuantity, 0);
  const isToday = filters.from === today() && filters.to === today();
  const filtering = !isToday || filters.fromBranchId !== "" || filters.toBranchId !== homeBranchId || filters.status !== "" || incoming;
  const branchName = (id: string) => branches.find((branch) => branch.branchId === id)?.branchName ?? "";
  const summary = [
    isToday ? "اليوم" : `${shortDay(filters.from)} – ${shortDay(filters.to)}`,
    !filters.fromBranchId && !filters.toBranchId ? "كل الفروع" : "",
    filters.fromBranchId ? `من ${branchName(filters.fromBranchId)}` : "",
    filters.toBranchId ? `إلى ${branchName(filters.toBranchId)}` : "",
    filters.status ? statusFilterText(filters.status) : "",
    incoming ? "الواردة إليّ" : "",
  ].filter(Boolean).join(" · ");

  return (
    <section className={withKeyboard ? "new-customer sales-review purchases has-keyboard" : "new-customer sales-review purchases"} dir="rtl" aria-label="استعراض التحويلات">
      <ScreenHeader title="استعراض التحويلات" onBack={onBack} />
      <div className="purchases-body" style={{ position: "relative" }}>
        <form className={filtersOpen ? "purchase-filters ledger-filters transfer-filters is-open" : "purchase-filters ledger-filters transfer-filters"} onSubmit={(event) => { event.preventDefault(); void load(filters, incoming); }}>
          <div className="ledger-filters-head">
            <span className="transfer-filters-summary">{summary}</span>
            <button type="button" className={filtering ? "ledger-filters-toggle is-active" : "ledger-filters-toggle"} aria-expanded={filtersOpen} onClick={() => setFiltersOpen((open) => !open)}>
              <SlidersHorizontal aria-hidden="true" />فلاتر{filtering ? <span className="ledger-filters-dot" aria-label="فلاتر مفعّلة" /> : null}
            </button>
          </div>
          <label className="purchase-field ledger-extra">من تاريخ<DateInput value={filters.from} onChange={(event) => change({ from: event.target.value })} /></label>
          <label className="purchase-field ledger-extra">إلى تاريخ<DateInput value={filters.to} onChange={(event) => change({ to: event.target.value })} /></label>
          <label className="purchase-field ledger-extra">من
            <select value={filters.fromBranchId} onChange={(event) => change({ fromBranchId: event.target.value })}>
              <option value="">كل الفروع</option>
              {branches.map((branch) => <option key={branch.branchId} value={branch.branchId}>{branch.branchName}</option>)}
            </select>
          </label>
          <label className="purchase-field ledger-extra">إلى
            <select value={filters.toBranchId} onChange={(event) => change({ toBranchId: event.target.value })}>
              <option value="">كل الفروع</option>
              {branches.map((branch) => <option key={branch.branchId} value={branch.branchId}>{branch.branchName}</option>)}
            </select>
          </label>
          <label className="purchase-field ledger-extra">الحالة
            <select value={filters.status} onChange={(event) => change({ status: event.target.value as TransferFilters["status"] })}>
              <option value="">الكل</option>
              <option value="Draft">مسودة</option>
              <option value="InTransit">بانتظار الاستلام</option>
              <option value="Received">مثبتة / مستلمة</option>
            </select>
          </label>
          <div className="purchase-filter-tools ledger-extra">
            <button type="button" onClick={() => change({ from: today(), to: today() })}><CalendarDays aria-hidden="true" />اليوم</button>
            <button type="button" onClick={() => change({ from: weekAgo(), to: today() })}><CalendarDays aria-hidden="true" />أسبوع</button>
            <button type="button" className={incoming ? "is-active" : undefined} aria-pressed={incoming} onClick={() => setIncoming((value) => !value)}><Inbox aria-hidden="true" />الواردة إليّ</button>
            <button type="submit"><RefreshCw aria-hidden="true" />تحديث</button>
          </div>
        </form>

        {incoming ? <p className="purchase-hint">التحويلات المرسلة إلى هذه النقطة وتنتظر تأكيد الاستلام.</p> : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {loading && !rows ? <Waiting label="جاري تحميل التحويلات…" /> : null}
        {loading && rows ? <Waiting variant="overlay" label="جاري التحديث…" /> : null}
        {rows ? (
          <div className="purchase-lines purchase-list">
            {rows.length === 0 ? <p className="purchase-empty">{incoming ? "لا توجد تحويلات واردة بانتظار الاستلام." : "لا توجد تحويلات بهذه الشروط."}</p> : (
              <table>
                <thead>
                  <tr>
                    <th>رقم التحويل</th>
                    <th>التاريخ</th>
                    <th>الوقت</th>
                    <th>من</th>
                    <th>إلى</th>
                    <th>الموظف</th>
                    <th>الأصناف</th>
                    <th>مجموع الكميات</th>
                    <th>الحالة</th>
                    <th>اختر</th>
                  </tr>
                </thead>
                <tbody>
                  {rows.map((row) => (
                    <tr key={row.transferId} ref={row.transferId === saved?.openedId ? openedRow : undefined} className="is-clickable" tabIndex={0} onClick={() => onOpen(row.transferId)} onKeyDown={(event) => { if (event.key === "Enter") onOpen(row.transferId); }}>
                      <td>{row.transferNumber}</td>
                      <td>{formatDate(row.sentAt ?? row.createdAt)}</td>
                      <td>{formatTime(row.sentAt ?? row.createdAt)}</td>
                      <td>{row.fromBranchName}</td>
                      <td>{row.toBranchName}{row.toPosNumber != null ? ` — ${pointText(row.toPosNumber, row.toPosName)}` : ""}</td>
                      <td>{row.sentByName ?? row.createdByName ?? "—"}</td>
                      <td>{row.lineCount}</td>
                      <td>{qty(row.totalQuantity)}</td>
                      <td>
                        <span className={row.status === "Draft" ? "purchase-badge" : row.status === "InTransit" ? "purchase-badge is-pending" : "purchase-badge is-approved"}>{statusText(row.status, row.requiresReceipt)}</span>
                        {row.hasDifference ? <span className="purchase-badge is-pending">فرق في الاستلام</span> : null}
                        {row.waitingBranches > 0 && row.status !== "Draft" ? <span className="purchase-badge" title="تصل قاعدة الفرع في أول مزامنة">بانتظار الفرع</span> : null}
                      </td>
                      <td><button type="button" className="nav-button" onClick={(event) => { event.stopPropagation(); onOpen(row.transferId); }}>اختر</button></td>
                    </tr>
                  ))}
                </tbody>
              </table>
            )}
            {rows.length > 0 ? <p className="purchase-sum">عدد التحويلات: <strong>{rows.length}</strong> · مجموع الكميات: <strong>{qty(quantity)}</strong></p> : null}
          </div>
        ) : null}
      </div>
      {desktopKeyboard ? <KeyboardToggle /> : null}
      {withKeyboard ? <FullKeyboard onEnter={() => void load(filters, incoming)} /> : null}
    </section>
  );
}
