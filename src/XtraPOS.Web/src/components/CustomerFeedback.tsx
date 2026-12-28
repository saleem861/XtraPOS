import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from "react";
import { BadgeDollarSign, CheckCircle2, MessageSquareWarning, Search, ShieldAlert, X } from "lucide-react";
import {
  COMPLAINTS_CHANGED,
  createSalesTargetsClient,
  isNewComplaint,
  TARGETS_CHANGED,
  type FeedbackAlerts,
  type FeedbackKind,
  type FeedbackRow,
  type ItemHit,
} from "../api/salesTargets";
import type { DeviceSession } from "../types/setup";
import { formatDateTime } from "../dateFormat";
import { normalizeDigits } from "../inventory/inventoryRules";
import { FullKeyboard } from "./FullKeyboard";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { ScreenHeader } from "./ScreenHeader";
import "./salesTargets.css";
import { WaitingText } from "./Waiting";

export interface FeedbackCustomer {
  customerId: string;
  customerNumber?: string | null;
  name?: string | null;
}

/** «فتح شكاوى الزبائن» من شارة الهيدر (الشاشة نفسها في الرئيسية). */
export const OPEN_COMPLAINTS = "xtrapos-open-complaints";

/** تحقق نموذج الملاحظة. يعيد نص الخطأ أو null. */
export function feedbackProblem(input: { kind: FeedbackKind | null; itemNumber: string; itemName: string; price: string; issue: string }): string | null {
  if (!input.kind) return "اختر نوع الملاحظة: الجودة أو السعر.";
  if (!input.itemNumber.trim() && !input.itemName.trim()) return "أدخل رقم الصنف أو اسمه.";
  if (input.kind === "Price") {
    const clean = normalizeDigits(input.price.trim());
    if (!clean || !/^\d+(\.\d+)?$/.test(clean)) return "أدخل السعر الذي يطلبه الزبون.";
  } else if (!input.issue.trim()) {
    return "اكتب مشكلة الجودة.";
  }
  return null;
}

/**
 * «ملاحظات الزبائن» من شاشة البيع: بطاقة ملاحظة على الجودة أو السعر، رقم الصنف واسمه،
 * ثم السعر المطلوب أو مشكلة الجودة. زبون البيع يُدرج تلقائياً، وإلا خانة رقم أو اسم الزبون حرة.
 * النافذة تملأ الشاشة، ومعها لوحة مفاتيح كاملة قابلة للطي (على الكمبيوتر).
 */
export function CustomerFeedbackDialog({ session, customer, onClose }: { session: DeviceSession; customer: FeedbackCustomer | null; onClose: () => void }) {
  const client = useMemo(() => createSalesTargetsClient(session), [session]);
  const [kind, setKind] = useState<FeedbackKind | null>(null);
  const [itemId, setItemId] = useState<string | null>(null);
  const [itemNumber, setItemNumber] = useState("");
  const [itemName, setItemName] = useState("");
  const [price, setPrice] = useState("");
  const [issue, setIssue] = useState("");
  const [customerText, setCustomerText] = useState("");
  const [hits, setHits] = useState<ItemHit[] | null>(null);
  const [message, setMessage] = useState("");
  const [saved, setSaved] = useState("");
  const [pending, setPending] = useState(false);
  const [keyboardOpen] = useFullKeyboardVisible();
  const desktop = typeof window.matchMedia === "function" && window.matchMedia("(pointer: fine) and (hover: hover)").matches;
  const knownCustomer = customer && customer.customerNumber !== "1" && customer.customerNumber !== "*" ? customer : null;
  const lookup = useRef(0);

  useEffect(() => {
    const onKey = (event: KeyboardEvent) => { if (event.key === "Escape") onClose(); };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  function reset() {
    setKind(null);
    setItemId(null);
    setItemNumber("");
    setItemName("");
    setPrice("");
    setIssue("");
    setCustomerText("");
    setHits(null);
    setMessage("");
  }

  async function findItem(text: string, byNumber: boolean) {
    const query = normalizeDigits(text.trim());
    if (!query) return;
    const ticket = ++lookup.current;
    try {
      const result = await client.searchItems(query);
      if (ticket !== lookup.current) return;
      const exact = result.items.find((item) => item.itemNumber === query);
      if (byNumber && exact) {
        choose(exact);
        return;
      }
      if (result.items.length === 1) {
        choose(result.items[0]);
        return;
      }
      setHits(result.items);
    } catch (error) {
      setMessage((error as Error).message);
    }
  }

  function choose(item: ItemHit) {
    setItemId(item.itemId);
    setItemNumber(item.itemNumber);
    setItemName(item.itemName ?? "");
    setHits(null);
    window.setTimeout(() => document.getElementById(kind === "Quality" ? "cf-issue" : "cf-price")?.focus(), 0);
  }

  const problem = feedbackProblem({ kind, itemNumber, itemName, price, issue });

  async function save(event?: FormEvent) {
    event?.preventDefault();
    if (problem) { setMessage(problem); return; }
    setPending(true);
    setMessage("");
    const free = customerText.trim();
    const freeIsNumber = /^[\d٠-٩]+$/.test(free);
    try {
      await client.createFeedback({
        kind: kind!,
        itemId,
        itemNumber: normalizeDigits(itemNumber.trim()),
        itemName: itemName.trim(),
        requestedPrice: kind === "Price" ? Number(normalizeDigits(price.trim())) : null,
        qualityIssue: kind === "Quality" ? issue.trim() : "",
        customerId: knownCustomer?.customerId ?? null,
        customerNumber: knownCustomer ? knownCustomer.customerNumber ?? "" : freeIsNumber ? normalizeDigits(free) : "",
        customerName: knownCustomer ? knownCustomer.name ?? "" : freeIsNumber ? "" : free,
      });
      setSaved(`تم حفظ ملاحظة ${kind === "Price" ? "السعر" : "الجودة"} على ${itemNumber || itemName}. وصلت للمدير والمشرف.`);
      reset();
      window.dispatchEvent(new Event(COMPLAINTS_CHANGED));
      window.dispatchEvent(new Event(TARGETS_CHANGED));
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setPending(false);
    }
  }

  return (
    <section className="new-customer cf-dialog" dir="rtl" role="dialog" aria-modal="true" aria-label="ملاحظات الزبائن">
      <header className="cf-bar">
        <MessageSquareWarning aria-hidden="true" />
        <strong>ملاحظات الزبائن</strong>
        <button type="button" className="cf-close" aria-label="إغلاق" onClick={onClose}><X aria-hidden="true" /></button>
      </header>
      <form className="cf-body" onSubmit={(event) => void save(event)}>
        <div className="cf-kinds" role="radiogroup" aria-label="نوع الملاحظة">
          <button type="button" role="radio" aria-checked={kind === "Quality"} className={`cf-kind is-quality${kind === "Quality" ? " is-on" : ""}`} onClick={() => { setKind("Quality"); setSaved(""); }}>
            <ShieldAlert aria-hidden="true" />
            <strong>الجودة</strong>
            <small>ملاحظة على جودة صنف</small>
          </button>
          <button type="button" role="radio" aria-checked={kind === "Price"} className={`cf-kind is-price${kind === "Price" ? " is-on" : ""}`} onClick={() => { setKind("Price"); setSaved(""); }}>
            <BadgeDollarSign aria-hidden="true" />
            <strong>السعر</strong>
            <small>ملاحظة على سعر صنف</small>
          </button>
        </div>

        <div className="cf-fields">
          <label className="st-field cf-number">
            <span>رقم الصنف</span>
            <span className="cf-input-row">
              <input
                value={itemNumber}
                inputMode="numeric"
                autoComplete="off"
                aria-label="رقم الصنف"
                onChange={(event) => { setItemNumber(event.target.value); setItemId(null); }}
                onBlur={() => { if (itemNumber.trim() && !itemId) void findItem(itemNumber, true); }}
                onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); void findItem(itemNumber, true); } }}
              />
            </span>
          </label>
          <label className="st-field cf-name">
            <span>اسم الصنف</span>
            <span className="cf-input-row">
              <input
                value={itemName}
                autoComplete="off"
                aria-label="اسم الصنف"
                onChange={(event) => { setItemName(event.target.value); setItemId(null); }}
                onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); void findItem(itemName, false); } }}
              />
              <button type="button" className="cf-find" aria-label="بحث الصنف" onClick={() => void findItem(itemName || itemNumber, !itemName)}><Search aria-hidden="true" /></button>
            </span>
          </label>
          {hits ? (
            <div className="st-hits cf-hits" aria-label="نتائج البحث">
              {hits.length === 0 ? <p className="st-muted">لا توجد أصناف مطابقة. يمكنك الحفظ بالاسم المكتوب.</p> : null}
              {hits.map((item) => (
                <button key={item.itemId} type="button" onClick={() => choose(item)}><b>{item.itemNumber}</b><span>{item.itemName || "صنف بدون اسم"}</span></button>
              ))}
            </div>
          ) : null}

          {kind === "Price" ? (
            <label className="st-field cf-price">
              <span>السعر المطلوب</span>
              <input id="cf-price" inputMode="decimal" autoComplete="off" value={price} onChange={(event) => setPrice(event.target.value)} aria-label="السعر المطلوب" placeholder="₪" />
            </label>
          ) : null}
          {kind === "Quality" ? (
            <label className="st-field cf-issue">
              <span>مشكلة الجودة</span>
              <textarea id="cf-issue" rows={2} maxLength={1000} value={issue} onChange={(event) => setIssue(event.target.value)} aria-label="مشكلة الجودة" />
            </label>
          ) : null}
          {!kind ? <p className="cf-pick">اختر بطاقة الجودة أو السعر أولاً.</p> : null}

          {knownCustomer ? (
            <div className="cf-customer" aria-label="الزبون">
              <span>الزبون</span>
              <strong>{knownCustomer.name || "—"}</strong>
              <small>رقم {knownCustomer.customerNumber ?? "—"}</small>
            </div>
          ) : (
            <label className="st-field cf-customer-free">
              <span>رقم أو اسم الزبون</span>
              <input value={customerText} autoComplete="off" maxLength={300} onChange={(event) => setCustomerText(event.target.value)} aria-label="رقم أو اسم الزبون" placeholder="اختياري" />
            </label>
          )}
        </div>

        {message ? <p className="form-error" role="alert">{message}</p> : null}
        {saved ? <p className="st-notice" role="status"><CheckCircle2 aria-hidden="true" />{saved}</p> : null}
        <div className="cf-actions">
          <button type="submit" className="primary-button" disabled={pending}>{pending ? "جاري الحفظ…" : "حفظ"}</button>
          <button type="button" className="ghost-button" onClick={() => { reset(); setSaved(""); }}>إلغاء</button>
          <button type="button" className="ghost-button" onClick={onClose}>إغلاق</button>
        </div>
      </form>
      {desktop ? <KeyboardToggle /> : null}
      {desktop && keyboardOpen ? <FullKeyboard onEnter={() => void save()} /> : null}
    </section>
  );
}

type ComplaintFilter = "Open" | "Done" | "all";

/** «شكاوى الزبائن» للمدير والمشرف: استعراض الملاحظات وتسجيل الإجراء المنفذ. */
export function CustomerComplaintsScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createSalesTargetsClient(session), [session]);
  const [filter, setFilter] = useState<ComplaintFilter>("Open");
  const [rows, setRows] = useState<FeedbackRow[] | null>(null);
  const [allBranches, setAllBranches] = useState(true);
  const [drafts, setDrafts] = useState<Record<string, string>>({});
  const [message, setMessage] = useState("");
  const [busy, setBusy] = useState("");

  const load = useCallback(async () => {
    try {
      const value = await client.listFeedback(filter === "all" ? undefined : filter);
      setRows(value.rows);
      setAllBranches(value.allBranches);
      setMessage("");
    } catch (error) {
      setRows((current) => current ?? []);
      setMessage((error as Error).message);
    }
  }, [client, filter]);

  useEffect(() => { void load(); }, [load]);
  useEffect(() => {
    markComplaintsSeen(session);
    window.dispatchEvent(new Event(COMPLAINTS_CHANGED));
  }, [session]);

  async function resolve(row: FeedbackRow) {
    const action = (drafts[row.feedbackId] ?? "").trim();
    if (!action) { setMessage("اكتب الإجراء المنفذ."); return; }
    setBusy(row.feedbackId);
    try {
      await client.resolveFeedback(row.feedbackId, action);
      setDrafts((current) => ({ ...current, [row.feedbackId]: "" }));
      await load();
      window.dispatchEvent(new Event(COMPLAINTS_CHANGED));
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setBusy("");
    }
  }

  return (
    <section className="card settings-screen st-screen cf-screen" dir="rtl">
      <ScreenHeader title="شكاوى الزبائن" onBack={onBack} />
      <div className="cf-filter">
        <div className="st-chips" role="radiogroup" aria-label="الحالة">
          {([["Open", "مفتوحة"], ["Done", "تم الإجراء"], ["all", "الكل"]] as [ComplaintFilter, string][]).map(([id, label]) => (
            <button key={id} type="button" role="radio" aria-checked={filter === id} className={filter === id ? "is-on" : undefined} onClick={() => setFilter(id)}>{label}</button>
          ))}
        </div>
        <small className="st-muted">{allBranches ? "كل الفروع" : "فرعك فقط"}</small>
      </div>
      {message ? <p className="form-error" role="alert">{message}</p> : null}
      {rows === null ? <WaitingText className="st-muted">جاري التحميل…</WaitingText> : null}
      {rows && rows.length === 0 ? <p className="st-muted">{filter === "Open" ? "لا توجد شكاوى مفتوحة." : "لا توجد ملاحظات."}</p> : null}
      <div className="cf-list">
        {(rows ?? []).map((row) => (
          <article key={row.feedbackId} className={`cf-card is-${row.kind === "Price" ? "price" : "quality"}${row.status === "Done" ? " is-done" : ""}`}>
            <header>
              <span className="cf-tag">{row.kind === "Price" ? <BadgeDollarSign aria-hidden="true" /> : <ShieldAlert aria-hidden="true" />}{row.kind === "Price" ? "السعر" : "الجودة"}</span>
              <small>{formatDateTime(row.createdAt)}</small>
            </header>
            <strong className="cf-item">{row.itemNumber ? <b>{row.itemNumber}</b> : null}{row.itemName || "صنف بدون اسم"}</strong>
            {row.kind === "Price"
              ? <p className="cf-detail">السعر المطلوب: <b>₪ {Number(row.requestedPrice ?? 0).toLocaleString("en-US", { maximumFractionDigits: 2 })}</b></p>
              : <p className="cf-detail">{row.qualityIssue}</p>}
            <dl className="cf-meta">
              <div><dt>الزبون</dt><dd>{row.customerName || row.customerNumber ? `${row.customerName ?? ""}${row.customerNumber ? ` (${row.customerNumber})` : ""}` : "—"}</dd></div>
              <div><dt>الموظف</dt><dd>{row.userName ?? "—"}</dd></div>
              <div><dt>الفرع</dt><dd>{row.branchName ?? "—"}</dd></div>
            </dl>
            {row.status === "Done" ? (
              <p className="cf-done"><CheckCircle2 aria-hidden="true" />{row.actionTaken}<small>{row.actionByName}{row.actionAt ? ` · ${formatDateTime(row.actionAt)}` : ""}</small></p>
            ) : (
              <div className="cf-resolve">
                <textarea
                  rows={2}
                  maxLength={1000}
                  placeholder="الإجراء المنفذ"
                  aria-label={`الإجراء المنفذ ${row.itemNumber ?? row.itemName ?? ""}`}
                  value={drafts[row.feedbackId] ?? ""}
                  onChange={(event) => setDrafts((current) => ({ ...current, [row.feedbackId]: event.target.value }))}
                />
                <button type="button" className="primary-button" disabled={busy === row.feedbackId || !(drafts[row.feedbackId] ?? "").trim()} onClick={() => void resolve(row)}>حفظ</button>
              </div>
            )}
          </article>
        ))}
      </div>
    </section>
  );
}

function seenKey(session: DeviceSession) {
  return `xtrapos.complaints.seenAt.${session.deviceId}`;
}

function readSeen(session: DeviceSession): string | null {
  try { return window.localStorage.getItem(seenKey(session)); } catch { return null; }
}

export function markComplaintsSeen(session: DeviceSession) {
  try { window.localStorage.setItem(seenKey(session), new Date().toISOString()); } catch { /* بلا تخزين: تبقى الشارة نابضة */ }
}

const ALERT_POLL_MS = 60000;

/**
 * شارة «شكاوى الزبائن» في هيدر المدير والمشرف: عدد المفتوحة. حمراء إن كان فيها جودة، كهرمانية للسعر فقط،
 * وتنبض عند وصول شكوى جديدة لم تُفتح القائمة بعدها. لغيرهما لا شيء.
 */
export function ComplaintsBadge({ session }: { session: DeviceSession }) {
  const client = useMemo(() => createSalesTargetsClient(session), [session]);
  const [alerts, setAlerts] = useState<FeedbackAlerts | null>(null);
  const [seen, setSeen] = useState(() => readSeen(session));
  const off = useRef(false);

  const load = useCallback(async () => {
    if (off.current) return;
    setSeen(readSeen(session));
    try {
      const value = await client.feedbackAlerts();
      if (value === null) { off.current = true; setAlerts(null); return; }
      setAlerts(value);
    } catch {
      // انقطاع مؤقت.
    }
  }, [client, session]);

  useEffect(() => {
    let stopped = false;
    const tick = () => { if (!stopped && !document.hidden) void load(); };
    tick();
    const timer = window.setInterval(tick, ALERT_POLL_MS);
    window.addEventListener(COMPLAINTS_CHANGED, tick);
    document.addEventListener("visibilitychange", tick);
    return () => {
      stopped = true;
      window.clearInterval(timer);
      window.removeEventListener(COMPLAINTS_CHANGED, tick);
      document.removeEventListener("visibilitychange", tick);
    };
  }, [load]);

  if (!alerts || !alerts.available || alerts.open === 0) return null;
  const fresh = isNewComplaint(alerts.latestAt, seen);
  const tone = alerts.quality > 0 ? "quality" : "price";
  const label = `شكاوى الزبائن: ${alerts.open} مفتوحة (جودة ${alerts.quality}، سعر ${alerts.price})${fresh ? "، جديدة" : ""}`;
  return (
    <button
      type="button"
      className={`cf-badge is-${tone}${fresh ? " is-new" : ""}`}
      title={label}
      aria-label={label}
      onClick={() => window.dispatchEvent(new Event(OPEN_COMPLAINTS))}
    >
      <MessageSquareWarning aria-hidden="true" />
      <span className="cf-badge-text">شكاوى</span>
      <b>{alerts.open}</b>
    </button>
  );
}
