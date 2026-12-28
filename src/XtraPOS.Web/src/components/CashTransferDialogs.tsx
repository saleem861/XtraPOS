import { useEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { deviceHeaders } from "../api/client";
import { formatDateTime } from "../dateFormat";
import { normalizeLoose } from "../offline/arabicSearch";
import type { DeviceSession } from "../types/setup";
import { WaitingText } from "./Waiting";

/**
 * تحويل واستقبال المال من شاشة الجرار (بديل BudgetTransferFormArabic / BudgetRecevingFormArabic).
 * الإرسال يُخصم من الجرار فوراً، والاستلام يضيف للجرار، والرفض يعيد المبلغ للمرسل بتحويل معاكس.
 */

export interface CashTransferView {
  transferId: string;
  reference: string;
  kind: "Transfer" | "Return";
  direction: "out" | "in";
  amount: number;
  /** «نقد ووصولات»: جزء النقد وجزء الوصولات من المبلغ (القديم كله نقد). */
  cashAmount?: number;
  receiptsAmount?: number;
  note: string | null;
  /** ملاحظة التحويل الأصلي إن كان هذا مرتجعاً (لزر «إعادة إرسال»). */
  originalNote?: string | null;
  fromBranch: string;
  fromStation: number;
  fromStationName: string;
  toBranch: string;
  toStation: number;
  toStationName: string;
  sentBy: string;
  sentAt: string;
  status: "Pending" | "Accepted" | "Rejected";
  statusText: string;
  receivedBy: string | null;
  receivedAt: string | null;
  rejectReason: string | null;
  relayed: boolean;
  canReject: boolean;
}

interface Destination {
  stationId: string;
  stationNumber: number;
  stationName: string;
  branchId: string;
  branchName: string;
  sameBranch: boolean;
}

export function newRequestId(): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") return crypto.randomUUID();
  const bytes = new Uint8Array(16);
  if (typeof crypto !== "undefined" && typeof crypto.getRandomValues === "function") crypto.getRandomValues(bytes);
  else for (let index = 0; index < 16; index += 1) bytes[index] = Math.floor(Math.random() * 256);
  bytes[6] = (bytes[6] & 0x0f) | 0x40;
  bytes[8] = (bytes[8] & 0x3f) | 0x80;
  const hex = [...bytes].map((value) => value.toString(16).padStart(2, "0")).join("");
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

/** يقبل الأرقام اللاتينية والعربية، وخانتين عشريتين على الأكثر. */
export function cleanAmount(value: string): string {
  const latin = value
    .replace(/[٠-٩]/g, (digit) => String(digit.charCodeAt(0) - 0x0660))
    .replace(/[٫,]/g, ".")
    .replace(/[^\d.]/g, "");
  const [whole, ...rest] = latin.split(".");
  return rest.length === 0 ? whole : `${whole}.${rest.join("").slice(0, 2)}`;
}

export function amountProblem(amount: string, confirm: string): string | null {
  if (!amount || !confirm) return "أدخل المبلغ مرتين.";
  if (Number(amount) !== Number(confirm)) return "المبلغ الأول لا يطابق المبلغ الثاني.";
  if (!(Number(amount) > 0)) return "المبلغ يجب أن يكون أكبر من صفر.";
  return null;
}

/** خانتا النقد والوصولات، كل واحدة مكررة. الفارغ صفر. null عند الصحة. */
export function splitProblem(cash: string, confirmCash: string, receipts: string, confirmReceipts: string): string | null {
  if (Number(cash || 0) !== Number(confirmCash || 0)) return "مبلغ النقد الأول لا يطابق الثاني.";
  if (Number(receipts || 0) !== Number(confirmReceipts || 0)) return "مبلغ الوصولات الأول لا يطابق الثاني.";
  if (!(Number(cash || 0) + Number(receipts || 0) > 0)) return "أدخل مبلغ النقد أو الوصولات.";
  return null;
}

/** جزء الوصولات من تحويل (القديم بلا وصولات). */
export function receiptsOf(item: Pick<CashTransferView, "receiptsAmount">): number {
  return Number(item.receiptsAmount ?? 0);
}

/** جزء النقد من تحويل. */
export function cashOf(item: Pick<CashTransferView, "amount" | "cashAmount" | "receiptsAmount">): number {
  return item.cashAmount ?? item.amount - receiptsOf(item);
}

function money(value: number) {
  return value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

/** أثر السطر على هذا الجرار: الصادر العادي يُخصم، والوارد المستلم يُضاف، والباقي لا أثر له. */
export function drawerSign(item: Pick<CashTransferView, "direction" | "kind" | "status">): "−" | "+" | "" {
  if (item.direction === "out") return item.kind === "Transfer" ? "−" : "";
  return item.status === "Accepted" ? "+" : "";
}

/** الملاحظة التي تنتقل مع «إعادة إرسال»: ملاحظة التحويل الأصلي كما هي، وإلا ملاحظة المرتجع. */
export function resendNote(item: Pick<CashTransferView, "note" | "originalNote">): string {
  return (item.originalNote ?? "").trim() || (item.note ?? "").trim();
}

/** سبب ثابت دائم (طلب المالك 23 ديسمبر 2026): سبب تحويل فقط، لا يسجّل ميزانية ولا نفقة. */
export const BUDGET_REASON = "ميزانية";
/** خانة حرة: يكتب المرسل السبب بنفسه. */
export const OTHER_REASON = "أخرى";

/** «ميزانية» أولاً، ثم وجهات الإنفاق كما هي، ثم «أخرى». بلا تكرار. */
export function transferReasons(names: string[]): string[] {
  const middle = names.map((name) => name.trim()).filter((name) => name && name !== BUDGET_REASON && name !== OTHER_REASON);
  return [BUDGET_REASON, ...new Set(middle), OTHER_REASON];
}

/** نص الملاحظة المحفوظ مع التحويل: السبب ثم التوضيح، فيظهر عند المستلم وفي حركات الجرار. */
export function noteWithReason(reason: string, note: string): string {
  return [reason.trim(), note.trim()].filter(Boolean).join(" — ");
}

/**
 * سبب التحويل (اختياري): نفس قائمة وجهات الإنفاق مطوية تحت زر واحد. السبب وصف فقط؛ التحويل لا يُسجَّل نفقة.
 */
function ReasonPicker({ reasons, value, onChange }: { reasons: string[]; value: string; onChange: (reason: string) => void }) {
  const [open, setOpen] = useState(false);
  const [search, setSearch] = useState("");
  const words = normalizeLoose(search).split(" ").filter(Boolean);
  // «أخرى» تبقى ظاهرة دائماً: من لم يجد سببه يكتبه.
  const shown = reasons.filter((name) => name === OTHER_REASON || words.every((word) => normalizeLoose(name).includes(word)));

  function pick(name: string) {
    onChange(name === value ? "" : name);
    setOpen(false);
    setSearch("");
  }

  return (
    <div className="cash-transfer-field">
      <span className="cash-transfer-label">سبب التحويل</span>
      <button type="button" className={`cash-transfer-reason-toggle${value ? " is-selected" : ""}`} aria-expanded={open} aria-label={`سبب التحويل: ${value || "بدون سبب"}`} onClick={() => setOpen((current) => !current)}>
        <span>{value || "اختر السبب (اختياري)"}</span>
        <span aria-hidden="true">{open ? "▲" : "▼"}</span>
      </button>
      {open ? (
        <div className="cash-transfer-reasons">
          <input
            type="search"
            autoComplete="off"
            aria-label="بحث في أسباب التحويل"
            placeholder="ابحث عن سبب"
            value={search}
            onChange={(event) => setSearch(event.target.value)}
            onKeyDown={(event) => {
              if (event.key !== "Enter" || event.nativeEvent.isComposing) return;
              // Enter يختار أول نتيجة بحث ولا ينتقل لمربع آخر.
              event.preventDefault();
              event.stopPropagation();
              if (words.length > 0 && shown[0] !== value) pick(shown[0]);
            }}
          />
          <div className="cash-transfer-reason-grid" role="radiogroup" aria-label="سبب التحويل">
            {shown.map((name) => (
              <button key={name} type="button" role="radio" aria-checked={name === value} className={`cash-transfer-reason${name === value ? " is-selected" : ""}`} onClick={() => pick(name)}>{name}</button>
            ))}
          </div>
        </div>
      ) : null}
    </div>
  );
}

/**
 * اختيار نقطة الوجهة: بطاقات كبيرة مجمعة حسب الفرع، تلتف تلقائياً (عمودان على الموبايل الطولي
 * وعدة أعمدة على الشاشات العرضية) بدل القائمة المنسدلة الصغيرة.
 */
function PointPicker({ destinations, value, onChange, rejectedBy }: {
  destinations: Destination[] | null;
  value: string;
  onChange: (stationId: string) => void;
  rejectedBy?: { branch: string; station: number } | null;
}) {
  const groups = useMemo(() => {
    const map = new Map<string, Destination[]>();
    for (const item of destinations ?? []) {
      const list = map.get(item.branchName) ?? [];
      list.push(item);
      map.set(item.branchName, list);
    }
    return [...map.entries()];
  }, [destinations]);

  if (destinations === null) return <WaitingText className="cash-transfer-muted">جاري تحميل النقاط…</WaitingText>;
  if (destinations.length === 0) return <p className="cash-transfer-empty">لا توجد نقاط مفعّلة للاستقبال.</p>;
  return (
    <div className="cash-transfer-points" role="radiogroup" aria-label="وجهة التحويل">
      {groups.map(([branch, items]) => (
        <section key={branch} className="cash-transfer-point-group">
          <h3>{branch}</h3>
          <div className="cash-transfer-point-grid">
            {items.map((item) => {
              const selected = item.stationId === value;
              const rejected = rejectedBy != null && rejectedBy.branch === item.branchName && rejectedBy.station === item.stationNumber;
              return (
                <button
                  key={item.stationId}
                  type="button"
                  role="radio"
                  aria-checked={selected}
                  className={`cash-transfer-point${selected ? " is-selected" : ""}${rejected ? " is-rejecter" : ""}`}
                  onClick={() => onChange(item.stationId)}
                >
                  <strong>نقطة {item.stationNumber}</strong>
                  {item.stationName ? <span>{item.stationName}</span> : null}
                  {rejected ? <small>رفضت هذا المبلغ</small> : null}
                </button>
              );
            })}
          </div>
        </section>
      ))}
    </div>
  );
}

function place(branch: string, station: number, name: string) {
  return `${branch} — نقطة ${station}${name ? ` (${name})` : ""}`;
}

async function readJson<T>(response: Response): Promise<T & { message?: string }> {
  try {
    return await response.json() as T & { message?: string };
  } catch {
    return {} as T & { message?: string };
  }
}

/**
 * Enter في نافذة التحويل ينتقل للمربع التالي بالترتيب (النقد ← كرر النقد ← الوصولات ← كرر الوصولات
 * ← التوضيح) ثم إلى زر الإرسال، بدل أن يرسل من أول مربع. Enter على زر الإرسال يرسل كالعادة.
 */
export function moveOnEnter(event: KeyboardEvent<HTMLFormElement>, onBlockedSubmit: () => void) {
  if (event.key !== "Enter" || event.shiftKey || event.altKey || event.ctrlKey || event.metaKey) return;
  if (event.nativeEvent.isComposing) return;
  const field = event.target as HTMLElement;
  if (!(field instanceof HTMLInputElement) || field.type === "checkbox" || field.type === "radio") return;
  event.preventDefault();
  const order = [...event.currentTarget.querySelectorAll<HTMLElement>("input:not([disabled]):not([type=hidden]), button[type=submit]")];
  const next = order[order.indexOf(field) + 1];
  if (!next) return;
  if (next instanceof HTMLButtonElement && next.disabled) {
    // الزر معطّل لنقص في المدخلات: أظهر السبب بدل أن يضيع الضغط.
    onBlockedSubmit();
    return;
  }
  next.focus();
  if (next instanceof HTMLInputElement) next.select();
}

export function SendIcon() {
  return (
    <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true" focusable="false">
      <path d="M12 20V9M7 14l5-5 5 5M5 4h14" fill="none" stroke="currentColor" strokeWidth="2.4" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

export function ReceiveIcon() {
  return (
    <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true" focusable="false">
      <path d="M12 4v11M7 10l5 5 5-5M5 20h14" fill="none" stroke="currentColor" strokeWidth="2.4" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

/**
 * شاشة الإرسال. مع resend (مبلغ مُرجَع): المبلغ ثابت والملاحظات تنتقل كما هي، ويختار المستخدم نقطة جديدة؛
 * عند «إعادة إرسال» يُرسل التحويل الجديد ثم يُستلم المرتجع فيختفي من «استقبال مبلغ» (أثرهما على الجرار صفر).
 */
export function CashTransferSendDialog({ session, onClose, onSent, resend }: {
  session: DeviceSession;
  onClose: () => void;
  onSent: () => void;
  resend?: CashTransferView | null;
}) {
  const [destinations, setDestinations] = useState<Destination[] | null>(null);
  const [stationId, setStationId] = useState("");
  const [amount, setAmount] = useState(() => (resend ? String(cashOf(resend)) : ""));
  const [confirm, setConfirm] = useState(() => (resend ? String(cashOf(resend)) : ""));
  const [receipts, setReceipts] = useState(() => (resend && receiptsOf(resend) > 0 ? String(receiptsOf(resend)) : ""));
  const [confirmReceipts, setConfirmReceipts] = useState(() => (resend && receiptsOf(resend) > 0 ? String(receiptsOf(resend)) : ""));
  const [note, setNote] = useState(() => (resend ? resendNote(resend) : ""));
  const [reasonNames, setReasonNames] = useState<string[]>([]);
  const [reason, setReason] = useState("");
  const [otherReason, setOtherReason] = useState("");
  const [message, setMessage] = useState("");
  const [pending, setPending] = useState(false);
  const [requestId, setRequestId] = useState(newRequestId);
  const [done, setDone] = useState<CashTransferView | null>(null);
  const cashInput = useRef<HTMLInputElement>(null);

  useEffect(() => {
    let alive = true;
    void fetch("/api/cash-transfers/destinations", { headers: deviceHeaders(session) })
      .then(async (response) => {
        const payload = await readJson<Destination[]>(response);
        if (!response.ok) throw new Error(payload.message || "تعذر تحميل وجهات التحويل.");
        if (alive) setDestinations(Array.isArray(payload) ? payload : []);
      })
      .catch((error: Error) => {
        if (!alive) return;
        setDestinations([]);
        setMessage(error.message);
      });
    return () => { alive = false; };
  }, [session]);

  useEffect(() => {
    // إعادة الإرسال تنقل ملاحظة التحويل الأصلي وفيها سببه.
    if (resend) return undefined;
    let alive = true;
    void fetch("/api/cash-transfers/reasons", { headers: deviceHeaders(session) })
      .then(async (response) => {
        const payload = await readJson<{ reasons?: string[] }>(response);
        if (alive && response.ok && Array.isArray(payload.reasons)) setReasonNames(payload.reasons);
      })
      // بلا قائمة يبقى «ميزانية» و«أخرى»؛ السبب لا يوقف التحويل.
      .catch(() => undefined);
    return () => { alive = false; };
  }, [session, resend]);

  const reasons = useMemo(() => transferReasons(reasonNames), [reasonNames]);
  const reasonText = reason === OTHER_REASON ? otherReason.trim() : reason;
  const target = destinations?.find((item) => item.stationId === stationId) ?? null;
  const problem = splitProblem(amount, confirm, receipts, confirmReceipts)
    ?? (reason === OTHER_REASON && !reasonText ? "اكتب سبب التحويل." : null);
  const mismatch = amount !== "" && confirm !== "" && Number(amount) !== Number(confirm);
  const receiptsMismatch = receipts !== "" && confirmReceipts !== "" && Number(receipts) !== Number(confirmReceipts);
  const cashValue = Number(amount || 0);
  const receiptsValue = Number(receipts || 0);
  const total = cashValue + receiptsValue;

  async function send() {
    setMessage("");
    if (!target) {
      setMessage("اختر وجهة التحويل.");
      return;
    }
    if (problem) {
      setMessage(problem);
      return;
    }
    setPending(true);
    try {
      const response = await fetch("/api/cash-transfers", {
        method: "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({
          requestId,
          toStationId: target.stationId,
          amount: cashValue,
          confirmAmount: Number(confirm || 0),
          receiptsAmount: receiptsValue,
          confirmReceiptsAmount: Number(confirmReceipts || 0),
          note: noteWithReason(reasonText, note) || null,
        }),
      });
      const payload = await readJson<{ transfer: CashTransferView }>(response);
      if (!response.ok || !payload.transfer) {
        setMessage(payload.message || "تعذر حفظ التحويل. حاول مرة أخرى.");
        return;
      }
      if (resend) {
        // المرتجع يُستلم بعد نجاح الإرسال فقط؛ الاستلام آمن للتكرار، ونفس رقم الطلب لا يرسل مرتين.
        const accept = await fetch(`/api/cash-transfers/${resend.transferId}/accept`, {
          method: "POST",
          headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
          body: "{}",
        });
        if (!accept.ok) {
          const failed = await readJson<object>(accept);
          setMessage(`أُرسل المبلغ للنقطة الجديدة، لكن تعذر إغلاق المبلغ المُرجَع: ${failed.message || "حاول مرة أخرى"}. اضغط «إعادة إرسال» مرة أخرى؛ لن يُرسل مرتين.`);
          return;
        }
        window.dispatchEvent(new Event("xtrapos-incoming-cash-changed"));
      }
      setDone(payload.transfer);
      setRequestId(newRequestId());
      onSent();
    } catch {
      // نفس رقم الطلب يبقى: إعادة المحاولة لا تخصم مرتين.
      setMessage(`انقطع الاتصال. اضغط «${resend ? "إعادة إرسال" : "تحويل"}» مرة أخرى؛ لن يُخصم المبلغ مرتين.`);
    } finally {
      setPending(false);
    }
  }

  return (
    <div className="modal-backdrop cash-transfer-backdrop" role="presentation">
      <div className="modal-card cash-transfer-dialog is-send" role="dialog" aria-modal="true" aria-label={resend ? "إعادة إرسال مبلغ" : "تحويل مبلغ"} dir="rtl">
        <header className="cash-transfer-head is-send">
          <span className="cash-transfer-head-icon"><SendIcon /></span>
          <div>
            <h2>{resend ? "إعادة إرسال مبلغ" : "تحويل مبلغ"}</h2>
            <p>{resend
              ? `المبلغ المُرجَع من ${place(resend.fromBranch, resend.fromStation, resend.fromStationName)}. اختر النقطة الجديدة.`
              : "يُخصم المبلغ من هذا الجرار فوراً ويصل للنقطة المختارة لتستلمه."}</p>
          </div>
        </header>
        {done ? (
          <div className="cash-transfer-done" role="status">
            <strong>تم التحويل</strong>
            <span className="cash-transfer-amount">₪ {money(done.amount)}</span>
            {receiptsOf(done) > 0 ? <span className="cash-transfer-split">نقد ₪ {money(cashOf(done))} · وصولات ₪ {money(receiptsOf(done))}</span> : null}
            {resend ? <span>أُغلق المبلغ المُرجَع وأُرسل من جديد.</span> : null}
            <span>إلى {place(done.toBranch, done.toStation, done.toStationName)}</span>
            {done.note ? <span className="cash-transfer-note">{done.note}</span> : null}
            <span className="cash-transfer-muted">رقم التحويل {done.reference}</span>
            <span className="cash-transfer-muted">{done.relayed ? "وصل إلى المركز." : "سيُرحَّل إلى المركز عند توفر الاتصال."}</span>
            <div className="cash-transfer-actions">
              {resend ? null : <button className="ghost-button" type="button" onClick={() => { setDone(null); setAmount(""); setConfirm(""); setReceipts(""); setConfirmReceipts(""); setNote(""); setReason(""); setOtherReason(""); }}>تحويل آخر</button>}
              <button className="primary-button" type="button" onClick={onClose}>إغلاق</button>
            </div>
          </div>
        ) : (
          <form className="cash-transfer-form" onSubmit={(event) => { event.preventDefault(); void send(); }} onKeyDown={(event) => moveOnEnter(event, () => void send())}>
            <div className="cash-transfer-field">
              <span className="cash-transfer-label">{resend ? "النقطة الجديدة" : "وجهة التحويل"}</span>
              <PointPicker
                destinations={destinations}
                value={stationId}
                onChange={(id) => {
                  setStationId(id);
                  // بعد اختيار النقطة يبدأ الإدخال من أول مربع مباشرة.
                  if (!resend && amount === "") window.setTimeout(() => cashInput.current?.focus(), 0);
                }}
                rejectedBy={resend ? { branch: resend.fromBranch, station: resend.fromStation } : null}
              />
            </div>
            {resend ? (
              <div className="cash-transfer-fixed">
                <span>المبلغ</span>
                <strong className="cash-transfer-amount">₪ {money(resend.amount)}</strong>
                {receiptsOf(resend) > 0 ? <span className="cash-transfer-split">نقد ₪ {money(cashOf(resend))} · وصولات ₪ {money(receiptsOf(resend))}</span> : null}
              </div>
            ) : (
            <>
              <div className="cash-transfer-pair">
                <label>النقد
                  <input ref={cashInput} inputMode="decimal" autoComplete="off" aria-label="النقد" value={amount} onChange={(event) => setAmount(cleanAmount(event.target.value))} />
                </label>
                <label>كرر النقد
                  <input inputMode="decimal" autoComplete="off" aria-label="كرر النقد" className={mismatch ? "is-mismatch" : undefined} value={confirm} onChange={(event) => setConfirm(cleanAmount(event.target.value))} />
                </label>
              </div>
              {mismatch ? <p className="form-error">مبلغا النقد غير متطابقين.</p> : null}
              <div className="cash-transfer-pair is-receipts">
                <label>الوصولات (فيزا وأوراق)
                  <input inputMode="decimal" autoComplete="off" aria-label="الوصولات" placeholder="لا يوجد" value={receipts} onChange={(event) => setReceipts(cleanAmount(event.target.value))} />
                </label>
                <label>كرر الوصولات
                  <input inputMode="decimal" autoComplete="off" aria-label="كرر الوصولات" placeholder="لا يوجد" className={receiptsMismatch ? "is-mismatch" : undefined} value={confirmReceipts} onChange={(event) => setConfirmReceipts(cleanAmount(event.target.value))} />
                </label>
              </div>
              {receiptsMismatch ? <p className="form-error">مبلغا الوصولات غير متطابقين.</p> : null}
            </>
            )}
            {resend ? null : <ReasonPicker reasons={reasons} value={reason} onChange={setReason} />}
            {reason === OTHER_REASON ? (
              <label>اكتب السبب
                <input autoFocus maxLength={100} aria-label="اكتب السبب" value={otherReason} onChange={(event) => setOtherReason(event.target.value)} />
              </label>
            ) : null}
            <label>{resend ? "الملاحظات" : "توضيح"}
              <input maxLength={reasonText ? 297 - reasonText.length : 300} aria-label="توضيح" value={note} onChange={(event) => setNote(event.target.value)} placeholder="اختياري" />
            </label>
            {target && !problem && resend ? (
              <p className="cash-transfer-summary">سيُغلق المبلغ المُرجَع ويُرسل <strong>₪ {money(total)}</strong> إلى {place(target.branchName, target.stationNumber, target.stationName)}. لا يتغير رصيد الجرار.</p>
            ) : target && !problem ? (
              <p className="cash-transfer-summary">
                سيُخصم <strong>₪ {money(total)}</strong>{receiptsValue > 0 ? <> (نقد ₪ {money(cashValue)} + وصولات ₪ {money(receiptsValue)})</> : null} من الجرار ويُرسل إلى {place(target.branchName, target.stationNumber, target.stationName)}.
              </p>
            ) : null}
            {message ? <p className="form-error">{message}</p> : null}
            <div className="cash-transfer-actions">
              <button className="ghost-button" type="button" onClick={onClose} disabled={pending}>إغلاق</button>
              <button className="primary-button" type="submit" disabled={pending || !target || problem !== null}>{pending ? (resend ? "جاري الإرسال…" : "جاري التحويل…") : resend ? "إعادة إرسال" : "تحويل"}</button>
            </div>
          </form>
        )}
      </div>
    </div>
  );
}

export function CashTransferReceiveDialog({ session, onClose, onChanged }: { session: DeviceSession; onClose: () => void; onChanged: () => void }) {
  const [incoming, setIncoming] = useState<CashTransferView[] | null>(null);
  const [recent, setRecent] = useState<CashTransferView[]>([]);
  const [message, setMessage] = useState("");
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState<string | null>(null);
  const [confirming, setConfirming] = useState<string | null>(null);
  // «نقد ووصولات»: تحويل فيه وصولات يُستلم بعد علامة على كل خانة (عددت النقد، راجعت الوصولات).
  const [checked, setChecked] = useState<{ cash: boolean; receipts: boolean }>({ cash: false, receipts: false });
  const [rejecting, setRejecting] = useState<string | null>(null);
  const [reason, setReason] = useState("");
  const [resending, setResending] = useState<CashTransferView | null>(null);

  async function load() {
    try {
      const response = await fetch("/api/cash-transfers", { headers: deviceHeaders(session) });
      const payload = await readJson<{ incoming: CashTransferView[]; recent: CashTransferView[] }>(response);
      if (!response.ok) {
        setMessage(payload.message || "تعذر تحميل التحويلات.");
        setIncoming([]);
        return;
      }
      setIncoming(payload.incoming ?? []);
      setRecent(payload.recent ?? []);
    } catch {
      setMessage("تعذر الاتصال. حاول مرة أخرى.");
      setIncoming([]);
    }
  }

  useEffect(() => { void load(); }, [session]); // eslint-disable-line react-hooks/exhaustive-deps

  async function act(transfer: CashTransferView, action: "accept" | "reject") {
    setMessage("");
    setNotice("");
    setBusy(transfer.transferId);
    try {
      const response = await fetch(`/api/cash-transfers/${transfer.transferId}/${action}`, {
        method: "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify(action === "reject" ? { reason: reason.trim() } : {}),
      });
      const payload = await readJson<{ transfer: CashTransferView }>(response);
      if (!response.ok) {
        setMessage(payload.message || "تعذر حفظ العملية.");
      } else {
        setNotice(payload.message || "تم.");
        setConfirming(null);
        setRejecting(null);
        setReason("");
        onChanged();
        // إشارة «مبلغ وارد» في الهيدر تتحدث فوراً.
        window.dispatchEvent(new Event("xtrapos-incoming-cash-changed"));
      }
      await load();
    } catch {
      setMessage("انقطع الاتصال. حدّث القائمة ثم حاول مرة أخرى.");
    } finally {
      setBusy(null);
    }
  }

  return (
    <div className="modal-backdrop cash-transfer-backdrop" role="presentation">
      <div className="modal-card cash-transfer-dialog is-wide" role="dialog" aria-modal="true" aria-label="استقبال مبلغ" dir="rtl">
        <header className="cash-transfer-head is-receive">
          <span className="cash-transfer-head-icon"><ReceiveIcon /></span>
          <div>
            <h2>استقبال مبلغ</h2>
            <p>استلم المبلغ ليُضاف إلى هذا الجرار، أو ارفضه ليعود إلى المرسل.</p>
          </div>
          <button className="ghost-button cash-transfer-refresh" type="button" onClick={() => void load()} disabled={busy !== null}>تحديث</button>
        </header>
        {notice ? <p className="cash-transfer-notice" role="status">{notice}</p> : null}
        {message ? <p className="form-error">{message}</p> : null}
        <section className="cash-transfer-incoming" aria-label="بانتظار الاستلام">
          {incoming === null ? <WaitingText className="cash-transfer-muted">جاري التحميل…</WaitingText> : null}
          {incoming !== null && incoming.length === 0 ? <p className="cash-transfer-empty">لا توجد مبالغ بانتظار الاستلام.</p> : null}
          {(incoming ?? []).map((item) => (
            <article key={item.transferId} className="cash-transfer-card">
              <div className="cash-transfer-card-main">
                <span className="cash-transfer-amount">₪ {money(item.amount)}</span>
                {receiptsOf(item) > 0 ? <span className="cash-transfer-split">نقد ₪ {money(cashOf(item))} · وصولات ₪ {money(receiptsOf(item))}</span> : null}
                <span>من {place(item.fromBranch, item.fromStation, item.fromStationName)}</span>
                <span className="cash-transfer-muted">{item.sentBy} · {formatDateTime(item.sentAt)} · {item.reference}</span>
                {item.kind === "Return" ? <span className="cash-transfer-tag">مبلغ مُرجَع</span> : null}
                {item.note ? <span className="cash-transfer-note">{item.note}</span> : null}
              </div>
              {rejecting === item.transferId ? (
                <div className="cash-transfer-reject">
                  <label>سبب الرفض
                    <input aria-label="سبب الرفض" maxLength={300} value={reason} onChange={(event) => setReason(event.target.value)} autoFocus />
                  </label>
                  <div className="cash-transfer-actions">
                    <button className="ghost-button" type="button" onClick={() => { setRejecting(null); setReason(""); }} disabled={busy !== null}>تراجع</button>
                    <button className="danger-button cash-transfer-button" type="button" onClick={() => void act(item, "reject")} disabled={busy !== null || reason.trim().length === 0}>تأكيد الرفض</button>
                  </div>
                </div>
              ) : confirming === item.transferId ? (
                <div className="cash-transfer-confirm">
                  {receiptsOf(item) > 0 ? (
                    <div className="cash-transfer-checks">
                      {cashOf(item) > 0 ? (
                        <label className="cash-transfer-check">
                          <input type="checkbox" checked={checked.cash} onChange={(event) => setChecked((value) => ({ ...value, cash: event.target.checked }))} />
                          عددت النقد ₪ {money(cashOf(item))}
                        </label>
                      ) : null}
                      <label className="cash-transfer-check">
                        <input type="checkbox" checked={checked.receipts} onChange={(event) => setChecked((value) => ({ ...value, receipts: event.target.checked }))} />
                        راجعت الوصولات ₪ {money(receiptsOf(item))}
                      </label>
                    </div>
                  ) : null}
                  <div className="cash-transfer-actions">
                    <button className="ghost-button" type="button" onClick={() => setConfirming(null)} disabled={busy !== null}>تراجع</button>
                    <button
                      className="primary-button"
                      type="button"
                      onClick={() => void act(item, "accept")}
                      disabled={busy !== null || (receiptsOf(item) > 0 && (!checked.receipts || (cashOf(item) > 0 && !checked.cash)))}
                    >
                      تأكيد استلام ₪ {money(item.amount)}
                    </button>
                  </div>
                </div>
              ) : (
                <div className="cash-transfer-actions">
                  {item.kind === "Return" && item.direction === "in" ? (
                    <button className="ghost-button cash-transfer-resend-button" type="button" onClick={() => { setConfirming(null); setRejecting(null); setResending(item); }} disabled={busy !== null}>إعادة إرسال</button>
                  ) : null}
                  {item.canReject ? (
                    <button className="ghost-button cash-transfer-reject-button" type="button" onClick={() => { setConfirming(null); setRejecting(item.transferId); setReason(""); }} disabled={busy !== null}>رفض</button>
                  ) : null}
                  <button className="primary-button" type="button" onClick={() => { setRejecting(null); setChecked({ cash: false, receipts: false }); setConfirming(item.transferId); }} disabled={busy !== null}>استلام</button>
                </div>
              )}
            </article>
          ))}
        </section>
        {recent.length > 0 ? (
          <section className="cash-transfer-history" aria-label="آخر التحويلات">
            <h3>آخر التحويلات</h3>
            <table>
              <thead>
                <tr><th>الوقت</th><th>الاتجاه</th><th>الطرف الآخر</th><th>المبلغ</th><th>الحالة</th></tr>
              </thead>
              <tbody>
                {recent.map((item) => (
                  <tr key={item.transferId}>
                    <td>{formatDateTime(item.sentAt)}</td>
                    <td>{item.direction === "out" ? (item.kind === "Return" ? "إرجاع صادر" : "صادر") : item.kind === "Return" ? "إرجاع وارد" : "وارد"}</td>
                    <td>
                      {item.direction === "out" ? place(item.toBranch, item.toStation, item.toStationName) : place(item.fromBranch, item.fromStation, item.fromStationName)}
                      {item.note ? <small className="cash-transfer-history-note">{item.note}</small> : null}
                    </td>
                    <td className={drawerSign(item) === "−" ? "is-short" : drawerSign(item) === "+" ? "is-over" : undefined}>
                      {drawerSign(item)} ₪ {money(item.amount)}
                      {receiptsOf(item) > 0 ? <small className="cash-transfer-split">منها وصولات ₪ {money(receiptsOf(item))}</small> : null}
                    </td>
                    <td>
                      <span className={`cash-transfer-status is-${item.status.toLowerCase()}`} title={item.rejectReason ?? undefined}>{item.statusText}</span>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </section>
        ) : null}
        <div className="cash-transfer-actions cash-transfer-footer">
          <button className="primary-button" type="button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
      {resending ? (
        <CashTransferSendDialog
          session={session}
          resend={resending}
          onClose={() => { setResending(null); void load(); }}
          onSent={() => { onChanged(); void load(); }}
        />
      ) : null}
    </div>
  );
}
