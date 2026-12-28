import { useCallback, useEffect, useMemo, useRef, useState, type FormEvent } from "react";
import { ScanWrap } from "./ScanButton";
import { CalendarRange, Clock, Pencil, Search, Target, Trash2, Trophy, UserRound, X } from "lucide-react";
import {
  addDays,
  createSalesTargetsClient,
  formatTargetValue,
  isoDate,
  METRICS,
  progressTone,
  SHIFTS,
  TARGETS_CHANGED,
  targetWho,
  type ItemHit,
  type ReportRow,
  type SalesTarget,
  type TargetDraft,
  type TargetMetric,
  type TargetProgress,
  type TargetScope,
  type TargetShift,
  type TargetsConfig,
  type TargetsReport,
} from "../api/salesTargets";
import type { DeviceSession } from "../types/setup";
import { normalizeDigits } from "../inventory/inventoryRules";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import "./salesTargets.css";
import { WaitingText } from "./Waiting";

interface FormState {
  targetId?: string;
  scopeType: TargetScope;
  shiftKind: TargetShift;
  userId: string;
  metric: TargetMetric;
  item: ItemHit | null;
  /** فارغ = كل العروض. */
  offerId: string;
  value: string;
  startDate: string;
  endDate: string;
}

function emptyForm(today: string): FormState {
  return { scopeType: "Shift", shiftKind: "All", userId: "", metric: "SalesTotal", item: null, offerId: "", value: "", startDate: today, endDate: addDays(today, 7) };
}

/** قيمة الهدف من نص المستخدم: أرقام عربية أو إنجليزية، أكبر من صفر. */
export function parseTargetValue(text: string, metric: TargetMetric): number | null {
  const clean = normalizeDigits(text.trim()).replace(/,/g, "");
  if (!clean || !/^\d+(\.\d+)?$/.test(clean)) return null;
  const value = Number(clean);
  if (!Number.isFinite(value) || value <= 0) return null;
  if (metric !== "SalesTotal" && !Number.isInteger(value)) return null;
  return value;
}

/**
 * «أهداف البائعين» (الإعدادات): هدف حسب الشيفت (الافتراضي) أو حسب الموظف، لكل منهما خياراته و«الكل».
 * الهدف لكل شيفت في اليوم أو لكل موظف في اليوم، من تاريخ البداية (اليوم) إلى النهاية (بعد أسبوع) افتراضياً.
 */
export function SalesTargetsSettingsScreen({ session, context, onBack }: { session: DeviceSession; context?: string; onBack: () => void }) {
  const client = useMemo(() => createSalesTargetsClient(session), [session]);
  const [config, setConfig] = useState<TargetsConfig | null>(null);
  const [form, setForm] = useState<FormState>(() => emptyForm(isoDate(new Date())));
  const [query, setQuery] = useState("");
  const [hits, setHits] = useState<ItemHit[] | null>(null);
  const [evening, setEvening] = useState("16:00");
  const [message, setMessage] = useState("");
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState(false);

  const apply = useCallback((value: TargetsConfig) => {
    setConfig(value);
    setEvening(value.eveningStart);
  }, []);

  useEffect(() => {
    let stop = false;
    void client.config()
      .then((value) => {
        if (stop) return;
        apply(value);
        setForm(emptyForm(value.today));
      })
      .catch((error: Error) => { if (!stop) setMessage(error.message); });
    return () => { stop = true; };
  }, [client, apply]);

  const metric = METRICS.find((entry) => entry.id === form.metric)!;
  const value = parseTargetValue(form.value, form.metric);

  async function search(event?: FormEvent) {
    event?.preventDefault();
    const text = normalizeDigits(query.trim());
    if (!text) return;
    setMessage("");
    try {
      const result = await client.searchItems(text);
      setHits(result.items);
      if (result.items.length === 1) pick(result.items[0]);
    } catch (error) {
      setMessage((error as Error).message);
    }
  }

  function pick(item: ItemHit) {
    setForm((current) => ({ ...current, item }));
    setHits(null);
    setQuery("");
    window.setTimeout(() => document.getElementById("st-value")?.focus(), 0);
  }

  function edit(target: SalesTarget) {
    setNotice("");
    setMessage("");
    setForm({
      targetId: target.targetId,
      scopeType: target.scopeType,
      shiftKind: target.shiftKind ?? "All",
      userId: target.userId ?? "",
      metric: target.metric,
      offerId: target.metric === "OfferCount" ? target.itemId ?? "" : "",
      item: target.metric === "ItemQty" && target.itemId ? { itemId: target.itemId, itemNumber: target.itemNumber ?? "", itemName: target.itemName } : null,
      value: String(target.targetValue),
      startDate: target.startDate,
      endDate: target.endDate,
    });
    document.querySelector(".st-form")?.scrollIntoView({ block: "start", behavior: "smooth" });
  }

  async function save(event: FormEvent) {
    event.preventDefault();
    if (!config) return;
    if (form.metric === "ItemQty" && !form.item) { setMessage("ابحث عن الصنف وحدده."); return; }
    if (value === null) { setMessage(form.metric === "SalesTotal" ? "أدخل المجموع الهدف (أكبر من صفر)." : "أدخل العدد الهدف (عدد صحيح أكبر من صفر)."); return; }
    if (form.endDate < form.startDate) { setMessage("تاريخ النهاية قبل تاريخ البداية."); return; }
    const draft: TargetDraft = {
      targetId: form.targetId,
      scopeType: form.scopeType,
      shiftKind: form.scopeType === "Shift" ? form.shiftKind : null,
      userId: form.scopeType === "Employee" && form.userId ? form.userId : null,
      metric: form.metric,
      itemId: form.metric === "ItemQty" ? form.item?.itemId ?? null : null,
      offerId: form.metric === "OfferCount" ? form.offerId || null : null,
      targetValue: value,
      startDate: form.startDate,
      endDate: form.endDate,
    };
    setBusy(true);
    setMessage("");
    try {
      apply(await client.save(draft));
      setNotice(form.targetId ? "تم تعديل الهدف." : "تم حفظ الهدف. يظهر تقدمه في شاشة البيع خلال دقيقة.");
      setForm(emptyForm(config.today));
      window.dispatchEvent(new Event(TARGETS_CHANGED));
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setBusy(false);
    }
  }

  async function remove(target: SalesTarget) {
    if (!window.confirm(`حذف هدف «${target.metricLabel}» (${targetWho(target)})؟`)) return;
    setBusy(true);
    try {
      apply(await client.remove(target.targetId));
      setNotice("تم حذف الهدف.");
      if (form.targetId === target.targetId && config) setForm(emptyForm(config.today));
      window.dispatchEvent(new Event(TARGETS_CHANGED));
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setBusy(false);
    }
  }

  async function saveEvening() {
    setBusy(true);
    try {
      apply(await client.saveEveningStart(evening));
      setNotice(`بداية الشيفت المسائي ${evening}.`);
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setBusy(false);
    }
  }

  const today = config?.today ?? "";
  const current = (config?.targets ?? []).filter((target) => target.endDate >= today);
  const past = (config?.targets ?? []).filter((target) => target.endDate < today);

  return (
    <section className="card settings-screen st-screen" dir="rtl">
      <ScreenHeader title="أهداف البائعين" context={context} onBack={onBack} />
      {!config && !message ? <WaitingText className="st-muted">جاري التحميل…</WaitingText> : null}
      <div className="st-layout">
        <form className="st-form st-panel" onSubmit={(event) => void save(event)} aria-label="هدف جديد">
          <h3><Target aria-hidden="true" />{form.targetId ? "تعديل الهدف" : "هدف جديد"}</h3>

          <div className="st-segment" role="radiogroup" aria-label="طريقة الهدف">
            {(["Shift", "Employee"] as TargetScope[]).map((scope) => (
              <button
                key={scope}
                type="button"
                role="radio"
                aria-checked={form.scopeType === scope}
                className={form.scopeType === scope ? "is-on" : undefined}
                onClick={() => setForm((value) => ({ ...value, scopeType: scope }))}
              >
                {scope === "Shift" ? <Clock aria-hidden="true" /> : <UserRound aria-hidden="true" />}
                {scope === "Shift" ? "حسب الشيفت" : "حسب الموظف"}
              </button>
            ))}
          </div>

          {form.scopeType === "Shift" ? (
            <div className="st-chips" role="radiogroup" aria-label="الشيفت">
              {SHIFTS.map((shift) => (
                <button key={shift.id} type="button" role="radio" aria-checked={form.shiftKind === shift.id} className={form.shiftKind === shift.id ? "is-on" : undefined} onClick={() => setForm((value) => ({ ...value, shiftKind: shift.id }))}>
                  {shift.label}
                </button>
              ))}
            </div>
          ) : (
            <label className="st-field">
              <span>الموظف</span>
              <select value={form.userId} onChange={(event) => setForm((value) => ({ ...value, userId: event.target.value }))} aria-label="الموظف">
                <option value="">الكل (كل موظف على حدة)</option>
                {(config?.employees ?? []).map((employee) => (
                  <option key={employee.userId} value={employee.userId}>{employee.name}{employee.employeeNumber ? ` (${employee.employeeNumber})` : ""}</option>
                ))}
              </select>
            </label>
          )}

          <div className="st-metrics" role="radiogroup" aria-label="نوع الهدف">
            {METRICS.map((entry) => (
              <button key={entry.id} type="button" role="radio" aria-checked={form.metric === entry.id} className={form.metric === entry.id ? "is-on" : undefined} onClick={() => setForm((value) => ({ ...value, metric: entry.id }))}>
                {entry.label}
              </button>
            ))}
          </div>

          {form.metric === "ItemQty" ? (
            <div className="st-item">
              {form.item ? (
                <div className="st-item-picked">
                  <b>{form.item.itemNumber}</b>
                  <span>{form.item.itemName || "صنف بدون اسم"}</span>
                  <button type="button" aria-label="تغيير الصنف" onClick={() => setForm((value) => ({ ...value, item: null }))}><X aria-hidden="true" /></button>
                </div>
              ) : (
                <div className="st-search">
                  <ScanWrap onScan={setQuery} then="enter">
                  <input
                    value={query}
                    onChange={(event) => setQuery(event.target.value)}
                    onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); void search(); } }}
                    placeholder="رقم أو اسم الصنف"
                    aria-label="بحث الصنف"
                    enterKeyHint="search"
                  />
                  </ScanWrap>
                  <button type="button" className="ghost-button" onClick={() => void search()}><Search aria-hidden="true" />بحث</button>
                </div>
              )}
              {hits ? (
                <div className="st-hits" aria-label="نتائج البحث">
                  {hits.length === 0 ? <p className="st-muted">لا توجد أصناف مطابقة.</p> : null}
                  {hits.map((item) => (
                    <button key={item.itemId} type="button" onClick={() => pick(item)}>
                      <b>{item.itemNumber}</b><span>{item.itemName || "صنف بدون اسم"}</span>
                    </button>
                  ))}
                </div>
              ) : null}
            </div>
          ) : null}

          {form.metric === "OfferCount" ? (
            <label className="st-field">
              <span>العرض</span>
              <select value={form.offerId} onChange={(event) => setForm((value) => ({ ...value, offerId: event.target.value }))} aria-label="العرض">
                <option value="">كل العروض</option>
                {(config?.offers ?? []).map((offer) => <option key={offer.offerId} value={offer.offerId}>{offer.name}</option>)}
                {form.offerId && !config?.offers?.some((offer) => offer.offerId === form.offerId) ? <option value={form.offerId}>عرض منتهٍ أو موقوف</option> : null}
              </select>
              {config && !config.offers?.length ? <small>لا توجد عروض عاملة. أضف عرضاً من بطاقة «العروض والحزم».</small> : null}
            </label>
          ) : null}

          <label className="st-field">
            <span>{form.metric === "SalesTotal" ? "المجموع الهدف" : form.metric === "ItemQty" ? "الكمية الهدف" : "العدد الهدف"}</span>
            <input id="st-value" inputMode="decimal" autoComplete="off" value={form.value} onChange={(event) => setForm((current) => ({ ...current, value: event.target.value }))} placeholder="0" aria-label="قيمة الهدف" />
            <small>{metric.hint} {form.scopeType === "Shift" ? "لكل شيفت في اليوم في كل فرع." : "لكل موظف في اليوم."}</small>
          </label>

          <div className="st-dates">
            <label className="st-field">
              <span>من تاريخ</span>
              <input type="date" value={form.startDate} onChange={(event) => setForm((value) => ({ ...value, startDate: event.target.value }))} aria-label="تاريخ البداية" />
            </label>
            <label className="st-field">
              <span>إلى تاريخ</span>
              <input type="date" value={form.endDate} min={form.startDate} onChange={(event) => setForm((value) => ({ ...value, endDate: event.target.value }))} aria-label="تاريخ النهاية" />
            </label>
          </div>

          {message ? <p className="form-error" role="alert">{message}</p> : null}
          {notice ? <p className="st-notice" role="status">{notice}</p> : null}
          <div className="st-actions">
            {form.targetId ? <button type="button" className="ghost-button" onClick={() => config && setForm(emptyForm(config.today))}>إلغاء التعديل</button> : null}
            <button type="submit" className="primary-button" disabled={busy || !config}>{form.targetId ? "حفظ التعديل" : "حفظ الهدف"}</button>
          </div>
        </form>

        <div className="st-side">
          <section className="st-panel st-evening" aria-label="بداية الشيفت المسائي">
            <label className="st-field">
              <span>بداية الشيفت المسائي</span>
              <input type="time" value={evening} onChange={(event) => setEvening(event.target.value)} aria-label="بداية الشيفت المسائي" />
            </label>
            <button type="button" className="ghost-button" disabled={busy || !config || evening === config?.eveningStart} onClick={() => void saveEvening()}>حفظ</button>
            <small className="st-muted">ما قبلها شيفت صباحي، وما بعدها مسائي.</small>
          </section>

          <section className="st-panel st-list" aria-label="الأهداف الحالية">
            <h3><CalendarRange aria-hidden="true" />الأهداف ({current.length})</h3>
            {config && current.length === 0 ? <p className="st-muted">لا توجد أهداف حالية. أضف هدفاً من النموذج.</p> : null}
            {current.map((target) => <TargetCard key={target.targetId} target={target} today={today} onEdit={() => edit(target)} onRemove={() => void remove(target)} />)}
            {past.length > 0 ? (
              <details className="st-past">
                <summary>أهداف منتهية ({past.length})</summary>
                {past.map((target) => <TargetCard key={target.targetId} target={target} today={today} onEdit={() => edit(target)} onRemove={() => void remove(target)} />)}
              </details>
            ) : null}
          </section>
        </div>
      </div>
    </section>
  );
}

function TargetCard({ target, today, onEdit, onRemove }: { target: SalesTarget; today: string; onEdit: () => void; onRemove: () => void }) {
  const upcoming = target.startDate > today;
  return (
    <article className={`st-card${upcoming ? " is-upcoming" : ""}`}>
      <div className="st-card-main">
        <strong>{target.metricLabel}{target.metric === "ItemQty" ? `: ${target.itemNumber ?? ""} ${target.itemName ?? ""}` : target.metric === "OfferCount" ? `: ${target.itemName ?? "كل العروض"}` : ""}</strong>
        <span>{targetWho(target)} · الهدف {formatTargetValue(target.metric, target.targetValue)}</span>
        <small>{target.startDate} ← {target.endDate}{upcoming ? " · لم يبدأ" : ""}</small>
      </div>
      <div className="st-card-tools">
        <button type="button" aria-label="تعديل الهدف" title="تعديل" onClick={onEdit}><Pencil aria-hidden="true" /></button>
        <button type="button" aria-label="حذف الهدف" title="حذف" className="is-danger" onClick={onRemove}><Trash2 aria-hidden="true" /></button>
      </div>
    </article>
  );
}

const PROGRESS_POLL_MS = 60000;

/**
 * مؤشر الأهداف في شاشة البيع (فوق لوحة الأرقام): أهداف الشيفت الحالي في الفرع وأهداف البائع اليوم.
 * طلب خلفي كل دقيقة وبعد كل بيعة، ولا يُعرض شيء إن لم تكن هناك أهداف. الألوان والحركة بـ CSS فقط.
 */
export function SalesTargetsGauge({ session, refreshKey }: { session: DeviceSession; refreshKey?: number }) {
  const client = useMemo(() => createSalesTargetsClient(session), [session]);
  const [progress, setProgress] = useState<TargetProgress | null>(null);
  const off = useRef(false);

  const load = useCallback(async () => {
    if (off.current) return;
    try {
      const value = await client.progress();
      if (value === null) { off.current = true; setProgress(null); return; }
      setProgress(value);
    } catch {
      // انقطاع مؤقت: تبقى آخر قراءة.
    }
  }, [client]);

  useEffect(() => {
    let stopped = false;
    const tick = () => { if (!stopped && !document.hidden) void load(); };
    tick();
    const timer = window.setInterval(tick, PROGRESS_POLL_MS);
    window.addEventListener(TARGETS_CHANGED, tick);
    document.addEventListener("visibilitychange", tick);
    return () => {
      stopped = true;
      window.clearInterval(timer);
      window.removeEventListener(TARGETS_CHANGED, tick);
      document.removeEventListener("visibilitychange", tick);
    };
  }, [load]);

  // بعد البيعة: المبيعات تصل المركز خلال ثوانٍ، فيُقرأ المؤشر بعد قليل.
  useEffect(() => {
    if (!refreshKey) return undefined;
    const timer = window.setTimeout(() => void load(), 4000);
    return () => window.clearTimeout(timer);
  }, [refreshKey, load]);

  if (!progress || progress.items.length === 0) return null;
  const average = progress.items.reduce((sum, item) => sum + Math.min(100, item.percent), 0) / progress.items.length;
  return (
    <section className={`st-gauge is-${progressTone(average)}`} aria-label="التقدم نحو الأهداف">
      <header>
        <Trophy aria-hidden="true" />
        <strong>الأهداف</strong>
        <small>{progress.shift}</small>
        <b>{Math.round(average)}%</b>
      </header>
      <ul>
        {progress.items.map((item) => {
          const tone = progressTone(item.percent);
          const width = Math.min(100, Math.max(0, item.percent));
          return (
            <li key={item.targetId} className={`is-${tone}`} title={`${item.label} · ${item.scope}`}>
              <span className="st-gauge-label">{item.label}</span>
              <span className="st-gauge-value">{formatTargetValue(item.metric, item.actual)} / {formatTargetValue(item.metric, item.target)}</span>
              <span className="st-gauge-bar" role="progressbar" aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(width)} aria-label={item.label}>
                <i style={{ transform: `scaleX(${width / 100})` }} />
              </span>
            </li>
          );
        })}
      </ul>
    </section>
  );
}

type ReportView = "all" | "Shift" | "Employee";

/** «أهداف الموظفين» (التدقيق والمراجعة): نتيجة كل هدف لكل يوم، لكل شيفت في فرع أو لكل موظف. */
export function SalesTargetsReportScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createSalesTargetsClient(session), [session]);
  const todayIso = useMemo(() => isoDate(new Date()), []);
  const [from, setFrom] = useState(() => addDays(todayIso, -6));
  const [to, setTo] = useState(todayIso);
  const [view, setView] = useState<ReportView>("all");
  const [onlyMissed, setOnlyMissed] = useState(false);
  const [report, setReport] = useState<TargetsReport | null>(null);
  const [message, setMessage] = useState("");
  const [loading, setLoading] = useState(false);

  const load = useCallback(async () => {
    setLoading(true);
    setMessage("");
    try {
      setReport(await client.report(from, to));
    } catch (error) {
      setMessage((error as Error).message);
    } finally {
      setLoading(false);
    }
  }, [client, from, to]);

  useEffect(() => { void load(); }, [load]);

  const rows = (report?.rows ?? []).filter((row) => (view === "all" || row.scopeType === view) && (!onlyMissed || !row.achieved));
  const achieved = rows.filter((row) => row.achieved).length;
  const rate = rows.length ? Math.round((achieved / rows.length) * 100) : 0;
  const leaders = useMemo(() => leaderboard(report?.rows ?? []), [report]);

  return (
    <section className="card settings-screen st-screen st-report" dir="rtl">
      <ScreenHeader title="أهداف الموظفين" onBack={onBack} />
      <FloatingFilters
        className="st-report-filters st-panel"
        active={view !== "all" || onlyMissed}
        summary={[view === "Shift" ? "حسب الشيفت" : view === "Employee" ? "حسب الموظف" : "", onlyMissed ? "غير المحققة" : ""].filter(Boolean).join(" · ")}
        resetKey={`${from}|${to}|${view}|${onlyMissed}`}
        main={<>
          <label className="st-field"><span>من</span><input type="date" value={from} max={to} onChange={(event) => setFrom(event.target.value)} aria-label="من تاريخ" /></label>
          <label className="st-field"><span>إلى</span><input type="date" value={to} min={from} onChange={(event) => setTo(event.target.value)} aria-label="إلى تاريخ" /></label>
        </>}
      >
        <div className="st-chips floating-wide" role="radiogroup" aria-label="العرض">
          {([["all", "الكل"], ["Shift", "حسب الشيفت"], ["Employee", "حسب الموظف"]] as [ReportView, string][]).map(([id, label]) => (
            <button key={id} type="button" role="radio" aria-checked={view === id} className={view === id ? "is-on" : undefined} onClick={() => setView(id)}>{label}</button>
          ))}
        </div>
        <label className="check-line st-missed"><input type="checkbox" checked={onlyMissed} onChange={(event) => setOnlyMissed(event.target.checked)} /><span>غير المحققة فقط</span></label>
      </FloatingFilters>
      {message ? <p className="form-error" role="alert">{message}</p> : null}
      <div className="st-summary">
        <div className={`st-stat is-${progressTone(rate)}`}><small>نسبة التحقيق</small><strong>{rate}%</strong><span>{achieved} من {rows.length}</span></div>
        <div className="st-stat"><small>الأهداف في الفترة</small><strong>{report?.targets.length ?? 0}</strong><span>الشيفت المسائي من {report?.eveningStart ?? "16:00"}</span></div>
        {leaders.length > 0 ? (
          <div className="st-stat st-leaders"><small>الأكثر تحقيقاً</small>{leaders.slice(0, 3).map((leader) => <span key={leader.name}><b>{leader.name}</b> {leader.done}/{leader.total}</span>)}</div>
        ) : null}
      </div>
      {loading && !report ? <WaitingText className="st-muted">جاري التحميل…</WaitingText> : null}
      {report && rows.length === 0 ? <p className="st-muted">لا توجد نتائج في هذه الفترة.</p> : null}
      {rows.length > 0 ? (
        <div className="st-table" role="table" aria-label="نتائج الأهداف">
          <div className="st-row is-head" role="row">
            <span role="columnheader">التاريخ</span>
            <span role="columnheader">الهدف</span>
            <span role="columnheader">الشيفت / الموظف</span>
            <span role="columnheader">المطلوب</span>
            <span role="columnheader">المنجز</span>
            <span role="columnheader">النسبة</span>
          </div>
          {rows.map((row) => <ReportLine key={`${row.targetId}-${row.date}-${row.shift}-${row.branchName}-${row.userId}`} row={row} />)}
        </div>
      ) : null}
    </section>
  );
}

function ReportLine({ row }: { row: ReportRow }) {
  const tone = progressTone(row.percent);
  return (
    <div className={`st-row is-${tone}`} role="row">
      <span role="cell" data-label="التاريخ">{row.date}</span>
      <span role="cell" data-label="الهدف" className="st-row-label">{row.label}</span>
      <span role="cell" data-label="الشيفت / الموظف">{row.scopeType === "Shift" ? `${row.shift ?? ""} · ${row.branchName ?? "—"}` : row.userName ?? "—"}</span>
      <span role="cell" data-label="المطلوب">{formatTargetValue(row.metric, row.target)}</span>
      <span role="cell" data-label="المنجز">
        {formatTargetValue(row.metric, row.actual)}
        {row.offerSales != null && row.actual !== 0 ? <small className="st-row-money"><span>مبيعات {formatTargetValue("SalesTotal", row.offerSales)}</span>{row.offerProfit != null ? <span>ربح {formatTargetValue("SalesTotal", row.offerProfit)}</span> : null}</small> : null}
      </span>
      <span role="cell" data-label="النسبة" className="st-row-percent">
        <span className="st-gauge-bar"><i style={{ transform: `scaleX(${Math.min(100, row.percent) / 100})` }} /></span>
        <b>{row.achieved ? "✓ " : ""}{row.percent}%</b>
      </span>
    </div>
  );
}

/** ترتيب الموظفين بعدد الأهداف المحققة (أهداف الموظف فقط). */
export function leaderboard(rows: ReportRow[]): { name: string; done: number; total: number }[] {
  const map = new Map<string, { name: string; done: number; total: number }>();
  for (const row of rows) {
    if (row.scopeType !== "Employee" || !row.userName) continue;
    const entry = map.get(row.userName) ?? { name: row.userName, done: 0, total: 0 };
    entry.total += 1;
    if (row.achieved) entry.done += 1;
    map.set(row.userName, entry);
  }
  return [...map.values()].filter((entry) => entry.done > 0).sort((a, b) => b.done - a.done || b.done / b.total - a.done / a.total);
}
