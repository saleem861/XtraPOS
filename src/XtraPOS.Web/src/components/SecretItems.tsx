import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from "react";
import { ScanButton } from "./ScanButton";
import { createPortal } from "react-dom";
import { AlertTriangle, X } from "lucide-react";
import {
  createSecretItemsClient,
  secretAlertLabel,
  withdrawAdvice,
  type SecretAlerts,
  type SecretBranchStatus,
  type SecretItem,
} from "../api/secretItems";
import type { ShortageClient } from "../api/shortages";
import { formatDateTime } from "../dateFormat";
import { formatQuantity, normalizeDigits, parseCountInput } from "../inventory/inventoryRules";
import type { DeviceSession } from "../types/setup";
import { distinctBy } from "../distinct";
import "./secretItems.css";

/** حدث يطلقه حفظ القائمة أو تثبيت جرد حتى يتحدث الإنذار دون انتظار الدورة التالية. */
export const SECRET_ITEMS_CHANGED = "xtrapos-secret-items-changed";

const POLL_MS = 60000;

/**
 * إنذار «الأصناف السرية» في الهيدر (المالك 19 ديسمبر 2026): يظهر في كل الشاشات لجهاز الفرع الذي فيه فائض،
 * ولكل نقطة مخزن (كل الفروع). يومض ولا يُخفى بالنقر؛ يتبع كمية الفرع الحالية ويزول وحده حين تعود ضمن الحد (المالك 2 يناير 2027).
 * النقر يفتح تقرير الفرع وتوصية السحب. طلب خلفي واحد كل دقيقة، يتوقف والنافذة مخفية.
 */
export function SecretItemsAlarm({ session }: { session: DeviceSession }) {
  const client = useMemo(() => createSecretItemsClient(session), [session]);
  const [alerts, setAlerts] = useState<SecretAlerts | null>(null);
  const [enabled, setEnabled] = useState(true);
  const [open, setOpen] = useState(false);
  const off = useRef(false);

  const load = useCallback(async () => {
    if (off.current) return;
    try {
      const value = await client.alerts();
      if (value === null) { off.current = true; setEnabled(false); setAlerts(null); return; }
      setAlerts(value);
    } catch {
      // انقطاع مؤقت: تبقى آخر حالة معروفة.
    }
  }, [client]);

  useEffect(() => {
    if (!enabled) return undefined;
    let stopped = false;
    const tick = () => { if (!stopped && !document.hidden) void load(); };
    tick();
    const timer = window.setInterval(tick, POLL_MS);
    document.addEventListener("visibilitychange", tick);
    window.addEventListener(SECRET_ITEMS_CHANGED, tick);
    return () => {
      stopped = true;
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange", tick);
      window.removeEventListener(SECRET_ITEMS_CHANGED, tick);
    };
  }, [enabled, load]);

  if (!enabled || !alerts || alerts.count === 0) return null;
  const label = secretAlertLabel(alerts);
  return (
    <>
      <button className="secret-alarm" type="button" title={label} aria-label={label} onClick={() => setOpen(true)}>
        <AlertTriangle aria-hidden="true" />
        <span className="secret-alarm-text">أصناف سرية فوق الحد</span>
        <b className="secret-alarm-count" aria-hidden="true">{alerts.count}</b>
      </button>
      {open ? createPortal(<SecretAlertsReport alerts={alerts} onClose={() => setOpen(false)} />, document.body) : null}
    </>
  );
}

/** تقرير التجاوز: لكل فرع آخر جرد، والأصناف المتجاوزة (الكمية الآن، الحد، الزائد)، وتوصية السحب. */
export function SecretAlertsReport({ alerts, onClose }: { alerts: SecretAlerts; onClose: () => void }) {
  useEffect(() => {
    const onKey = (event: KeyboardEvent) => { if (event.key === "Escape") onClose(); };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  return (
    <div className="secret-report-backdrop" role="presentation" onClick={onClose}>
      <section className="secret-report" role="dialog" aria-modal="true" aria-label="تقرير الأصناف السرية" dir="rtl" onClick={(event) => event.stopPropagation()}>
        <header className="secret-report-head">
          <span className="secret-report-icon" aria-hidden="true"><AlertTriangle /></span>
          <div>
            <strong>الأصناف السرية تجاوزت الحد الأقصى</strong>
            <small>{alerts.warehouse ? "تقرير المخزن: كل الفروع التي فيها فائض" : "في هذا الفرع"}</small>
          </div>
          <button type="button" className="secret-report-close" aria-label="إغلاق" onClick={onClose}><X aria-hidden="true" /></button>
        </header>
        <div className="secret-report-body">
          {alerts.branches.map((branch) => (
            <article key={branch.branchId} className="secret-report-branch">
              <h3>تجاوزت الأصناف السرية الحد الأقصى في {branch.branchName}</h3>
              <small>آخر جرد: {formatDateTime(branch.countedAt)}{branch.countedBy ? ` · ${branch.countedBy}` : ""}</small>
              <div className="secret-report-lines">
                <div className="secret-report-line is-head" aria-hidden="true">
                  <span>الصنف</span><span>الكمية الآن</span><span>الحد</span><span>الزائد</span>
                </div>
                {branch.items.map((line) => (
                  <div key={line.itemId} className="secret-report-line">
                    <span className="secret-report-item">
                      <b>{line.itemNumber}</b>
                      <em>{line.itemName || "صنف بدون اسم"}</em>
                    </span>
                    <span data-label="الكمية الآن">{formatQuantity(line.quantity ?? line.counted)}</span>
                    <span data-label="الحد">{formatQuantity(line.maxQuantity)}</span>
                    <span data-label="الزائد" className="secret-report-excess">{formatQuantity(line.excess)}</span>
                  </div>
                ))}
              </div>
              <p className="secret-report-advice" role="note">التوصية: {withdrawAdvice(branch)}</p>
            </article>
          ))}
        </div>
        <footer className="secret-report-foot">
          <small>يتحدث الإنذار مع كل بيع أو تحويل أو جرد، ويزول وحده حين تعود الكمية ضمن الحد.</small>
          <button type="button" className="primary-button" onClick={onClose}>إغلاق</button>
        </footer>
      </section>
    </div>
  );
}

interface DraftItem extends SecretItem {
  text: string;
}

function toDraft(items: SecretItem[]): DraftItem[] {
  return items.map((item) => ({ ...item, text: formatQuantity(item.maxQuantity) }));
}

/**
 * «تحديد جرد الأصناف السرية» (للمدير، صلاحية «تحديد جرد»): بحث صنف ← إضافة ← الكمية القصوى ← حفظ.
 * القائمة تُعيَّن لكل فرع بيع، ويجردها الموظف يومياً من «الجرد ← اختر نوع الجرد ← جرد الأصناف السرية».
 */
export function SecretItemsPanel({ session, shortageClient, onMessage, onBusy }: {
  session: DeviceSession;
  shortageClient: ShortageClient;
  onMessage: (message: string) => void;
  onBusy: (label: string) => void;
}) {
  const client = useMemo(() => createSecretItemsClient(session), [session]);
  const [items, setItems] = useState<DraftItem[]>([]);
  const [saved, setSaved] = useState("");
  const [branches, setBranches] = useState<SecretBranchStatus[]>([]);
  const [loaded, setLoaded] = useState(false);
  const [query, setQuery] = useState("");
  const [results, setResults] = useState<{ itemId: string; itemNumber: string; itemName: string | null }[] | null>(null);
  const [notice, setNotice] = useState("");

  const apply = useCallback((value: { items: SecretItem[]; branches: SecretBranchStatus[] }) => {
    const draft = toDraft(value.items);
    setItems(draft);
    setSaved(signature(draft));
    setBranches(distinctBy(value.branches, (branch) => branch.branchName));
    setLoaded(true);
  }, []);

  useEffect(() => {
    let stop = false;
    onBusy("جاري التحميل...");
    void client.load()
      .then((value) => { if (!stop) apply(value); })
      .catch((error: Error) => { if (!stop) { onMessage(error.message); setLoaded(true); } })
      .finally(() => { if (!stop) onBusy(""); });
    return () => { stop = true; };
  }, [client, apply, onBusy, onMessage]);

  const chosen = useMemo(() => new Set(items.map((item) => item.itemId)), [items]);
  const dirty = loaded && signature(items) !== saved;
  const invalid = items.filter((item) => parseCountInput(item.text) === null);

  async function search(event?: FormEvent) {
    event?.preventDefault();
    const text = normalizeDigits(query.trim());
    if (!text) { onMessage("اكتب اسم أو رقم الصنف."); return; }
    onMessage("");
    onBusy("جاري البحث...");
    try {
      const value = await shortageClient.searchItems(text, true);
      setResults(distinctBy(value.items, (item) => item.itemNumber));
    } catch (error) {
      onMessage((error as Error).message);
    } finally {
      onBusy("");
    }
  }

  function add(item: { itemId: string; itemNumber: string; itemName: string | null }) {
    if (chosen.has(item.itemId)) return;
    setNotice("");
    setItems((current) => [{ ...item, maxQuantity: 0, text: "" }, ...current]);
    window.setTimeout(() => document.getElementById(`secret-max-${item.itemId}`)?.focus(), 0);
  }

  function remove(itemId: string) {
    setNotice("");
    setItems((current) => current.filter((item) => item.itemId !== itemId));
  }

  async function save() {
    if (invalid.length > 0) {
      onMessage(`اكتب الكمية القصوى (صفر أو أكثر) لكل صنف: ${invalid.slice(0, 5).map((item) => item.itemNumber).join("، ")}`);
      return;
    }
    onMessage("");
    onBusy("جاري الحفظ...");
    try {
      const value = await client.save(items.map((item) => ({ itemId: item.itemId, maxQuantity: parseCountInput(item.text) ?? 0 })));
      apply(value);
      setNotice(value.items.length > 0
        ? `تم حفظ ${value.items.length} صنفاً سرياً. يظهر «جرد الأصناف السرية» مع أنواع الجرد لكل فرع خلال دقيقة.`
        : "أُفرغت القائمة، فأُوقف جرد الأصناف السرية في الفروع.");
      window.dispatchEvent(new Event(SECRET_ITEMS_CHANGED));
    } catch (error) {
      onMessage((error as Error).message);
    } finally {
      onBusy("");
    }
  }

  return (
    <div className="secret-panel">
      <p className="secret-panel-intro">
        أصناف يجب جردها يومياً في كل فرع، ولكل صنف الكمية القصوى المسموحة في الفرع. إذا تجاوزت كمية الفرع الحد يظهر إنذار في الفرع وفي المخزن، ويزول وحده حين تعود ضمن الحد.
      </p>
      {notice ? <p className="inventory-notice" role="status">{notice}</p> : null}

      <section className="secret-panel-search" aria-label="إضافة صنف">
        <form className="secret-search-form" onSubmit={(event) => void search(event)}>
          <span className="secret-search-field">
            <input value={query} onChange={(event) => setQuery(event.target.value)} placeholder="اسم أو رقم الصنف" aria-label="اسم أو رقم الصنف" enterKeyHint="search" />
            {query ? <button type="button" aria-label="مسح البحث" onClick={() => { setQuery(""); setResults(null); }}>×</button> : null}
            <ScanButton onScan={setQuery} then="submit" />
          </span>
          <button type="submit" className="primary-button">بحث</button>
        </form>
        {results ? (
          <div className="secret-results" aria-label="نتائج البحث">
            {results.length === 0 ? <p className="inventory-hint">لا توجد أصناف مطابقة.</p> : null}
            {results.slice(0, 50).map((item) => {
              const picked = chosen.has(item.itemId);
              return (
                <button key={item.itemId} type="button" className={picked ? "secret-result is-picked" : "secret-result"} disabled={picked} onClick={() => add(item)}>
                  <b>{item.itemNumber}</b>
                  <span>{item.itemName || "صنف بدون اسم"}</span>
                  <em>{picked ? "مضاف" : "إضافة"}</em>
                </button>
              );
            })}
            {results.length > 50 ? <small className="inventory-hint">تظهر أول 50 نتيجة. ضيّق البحث.</small> : null}
          </div>
        ) : null}
      </section>

      <section className="secret-panel-list" aria-label="الأصناف السرية">
        <h3>الأصناف السرية ({items.length})</h3>
        {loaded && items.length === 0 ? <p className="inventory-hint">لا توجد أصناف سرية بعد. ابحث عن صنف وأضفه.</p> : null}
        {items.map((item) => {
          const bad = parseCountInput(item.text) === null;
          return (
            <div key={item.itemId} className="secret-row">
              <span className="secret-row-item">
                <b>{item.itemNumber}</b>
                <span>{item.itemName || "صنف بدون اسم"}</span>
              </span>
              <label className={bad ? "secret-row-max is-invalid" : "secret-row-max"}>
                <span>الحد الأقصى</span>
                <input
                  id={`secret-max-${item.itemId}`}
                  inputMode="decimal"
                  value={item.text}
                  placeholder="0"
                  aria-label={`الكمية القصوى ${item.itemNumber}`}
                  onFocus={(event) => event.currentTarget.select()}
                  onChange={(event) => {
                    const text = event.target.value;
                    setItems((current) => current.map((entry) => entry.itemId === item.itemId ? { ...entry, text } : entry));
                  }}
                />
              </label>
              <button type="button" className="secret-row-remove" aria-label={`إزالة ${item.itemNumber}`} onClick={() => remove(item.itemId)}><X aria-hidden="true" /></button>
            </div>
          );
        })}
      </section>

      {branches.length > 0 ? (
        <section className="secret-panel-branches" aria-label="حالة الفروع">
          <h3>آخر جرد في الفروع</h3>
          {branches.map((branch) => (
            <div key={branch.branchId} className={branch.excessItems > 0 ? "secret-branch is-over" : "secret-branch"}>
              <b>{branch.branchName}</b>
              <span>{branch.lastCountAt ? formatDateTime(branch.lastCountAt) : "لم يُجرد بعد"}</span>
              <em>{branch.excessItems > 0 ? `${branch.excessItems} فوق الحد` : branch.lastCountAt ? "ضمن الحد" : "—"}</em>
            </div>
          ))}
        </section>
      ) : null}

      <div className="secret-panel-save">
        <span className="inventory-hint" role="status">{dirty ? "تغييرات غير محفوظة" : `${items.length} صنف`}</span>
        <button type="button" className="primary-button" disabled={!dirty} onClick={() => void save()}>حفظ الأصناف السرية</button>
      </div>
    </div>
  );
}

function signature(items: readonly DraftItem[]): string {
  return items.map((item) => `${item.itemId}=${normalizeDigits(item.text.trim())}`).sort().join("|");
}
