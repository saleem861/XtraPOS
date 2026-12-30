import { useCallback, useEffect, useMemo, useState, type FormEvent } from "react";
import { CalendarRange, ChartNoAxesColumnIncreasing, CirclePlus, Gift, Minus, Pencil, Plus, Power, Search, Trash2, X } from "lucide-react";
import { createOffersClient, type OfferDefinition, type OfferItemInfo, type OfferReportLine, type OffersConfig, type OffersReport } from "../api/offers";
import { addDays, isoDate } from "../api/salesTargets";
import { componentLabel } from "../cart/offers";
import { normalizeDigits } from "../inventory/inventoryRules";
import type { DeviceSession } from "../types/setup";
import { FloatingFilters } from "./FloatingFilters";
import { ScanWrap } from "./ScanButton";
import { ScreenHeader } from "./ScreenHeader";
import "./salesTargets.css";
import "./offers.css";
import { WaitingText } from "./Waiting";

interface FormComponent { quantity: string; items: OfferItemInfo[] }

interface FormState {
  offerId: string | null;
  name: string;
  components: FormComponent[];
  price: string;
  maxPerSale: string;
  branchIds: string[];
  startDate: string;
  endDate: string;
  isActive: boolean;
}

function emptyForm(today: string): FormState {
  return { offerId: null, name: "", components: [], price: "", maxPerSale: "", branchIds: [], startDate: today, endDate: addDays(today, 14), isActive: true };
}

const amount = new Intl.NumberFormat("en-US", { maximumFractionDigits: 2 });
const money = (value: number) => amount.format(value);

/** رقم موجب من نص المستخدم (أرقام عربية أو إنجليزية)، أو null. */
export function parseAmount(text: string, places: number): number | null {
  const clean = normalizeDigits(text.trim());
  if (!new RegExp(`^\\d+(\\.\\d{1,${places}})?$`).test(clean)) return null;
  const value = Number(clean);
  return value > 0 ? value : null;
}

/** السعر العادي والتكلفة لحزمة واحدة. المجموعة تُحسب بأقل سعر وأعلى تكلفة، فالربح المعروض هو الأقل. */
export function offerFigures(components: { quantity: number | null; items: OfferItemInfo[] }[], price: number | null) {
  let regular: number | null = 0;
  let cost: number | null = 0;
  for (const component of components) {
    const prices = component.items.map((item) => item.price);
    const costs = component.items.map((item) => item.cost);
    if (component.quantity === null) return { regular: null, saving: null, profit: null };
    regular = regular === null || prices.length === 0 || prices.some((value) => value == null) ? null : regular + Math.min(...(prices as number[])) * component.quantity;
    cost = cost === null || costs.length === 0 || costs.some((value) => value == null) ? null : cost + Math.max(...(costs as number[])) * component.quantity;
  }
  return {
    regular: components.length ? regular : null,
    saving: components.length && regular !== null && price !== null ? regular - price : null,
    profit: components.length && cost !== null && price !== null ? price - cost : null,
  };
}

/** اسم تلقائي إن لم يكتب المستخدم اسماً: «3 × ماء» أو «معسل فرنسي + فحم». */
export function autoOfferName(components: FormComponent[]): string {
  const parts = components.map((component) => {
    const label = component.items[0]?.itemName || component.items[0]?.itemNumber || "";
    return component.quantity.trim() === "1" ? label : `${component.quantity.trim()} × ${label}`;
  });
  return parts.join(" + ").slice(0, 150);
}

/**
 * «العروض والحزم» (الإعدادات والأصناف): حزمة من صنف أو أكثر بسعر واحد، أو كمية من صنف بسعر (الثلاثة بعشرة).
 * يُطبَّق وحده في شاشة البيع. وتبويب «الأداء»: ما بيع من كل عرض وربحه ونسبة من أخذه، لكل بائع وفرع.
 */
export function OffersScreen({ session, context, onBack }: { session: DeviceSession; context?: string; onBack: () => void }) {
  const client = useMemo(() => createOffersClient(session), [session]);
  const [tab, setTab] = useState<"offers" | "report">("offers");
  return (
    <section className="card settings-screen st-screen of-screen" dir="rtl">
      <ScreenHeader title="العروض والحزم" context={context} onBack={onBack} />
      <div className="st-segment of-tabs" role="tablist" aria-label="العروض والحزم">
        <button type="button" role="tab" aria-selected={tab === "offers"} className={tab === "offers" ? "is-on" : undefined} onClick={() => setTab("offers")}><Gift aria-hidden="true" />العروض</button>
        <button type="button" role="tab" aria-selected={tab === "report"} className={tab === "report" ? "is-on" : undefined} onClick={() => setTab("report")}><ChartNoAxesColumnIncreasing aria-hidden="true" />الأداء</button>
      </div>
      {tab === "offers" ? <OffersEditor client={client} /> : <OffersPerformance client={client} />}
    </section>
  );
}

type Client = ReturnType<typeof createOffersClient>;

function OffersEditor({ client }: { client: Client }) {
  const [config, setConfig] = useState<OffersConfig | null>(null);
  const [form, setForm] = useState<FormState>(() => emptyForm(isoDate(new Date())));
  // إلى أين يذهب الصنف المختار: جزء جديد (null)، أو بديل داخل جزء موجود.
  const [groupOf, setGroupOf] = useState<number | null>(null);
  const [query, setQuery] = useState("");
  const [hits, setHits] = useState<OfferItemInfo[] | null>(null);
  const [message, setMessage] = useState("");
  const [notice, setNotice] = useState("");
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    let stop = false;
    void client.config()
      .then((value) => { if (!stop) { setConfig(value); setForm(emptyForm(value.today)); } })
      .catch((error: Error) => { if (!stop) setMessage(error.message); });
    return () => { stop = true; };
  }, [client]);

  const price = parseAmount(form.price, 2);
  const figures = offerFigures(form.components.map((component) => ({ quantity: parseAmount(component.quantity, 3), items: component.items })), price);
  const autoName = autoOfferName(form.components);

  function reset(today = config?.today) {
    setForm(emptyForm(today ?? isoDate(new Date())));
    setGroupOf(null);
    setHits(null);
    setQuery("");
  }

  async function search(event?: FormEvent) {
    event?.preventDefault();
    const text = normalizeDigits(query.trim());
    if (!text) return;
    setMessage("");
    try {
      const { items } = await client.items(text);
      const exact = items.find((item) => item.itemNumber === text);
      if (exact || items.length === 1) pick(exact ?? items[0]!);
      else setHits(items);
    } catch (error) {
      setMessage((error as Error).message);
    }
  }

  function pick(item: OfferItemInfo) {
    if (form.components.some((component) => component.items.some((entry) => entry.itemId === item.itemId))) {
      setMessage(`«${item.itemName || item.itemNumber}» موجود في العرض. زد كميته بدل تكراره.`);
      return;
    }
    setForm((current) => ({
      ...current,
      components: groupOf === null
        ? [...current.components, { quantity: "1", items: [item] }]
        : current.components.map((component, index) => (index === groupOf ? { ...component, items: [...component.items, item] } : component)),
    }));
    setMessage("");
    setHits(null);
    setQuery("");
    setGroupOf(null);
  }

  function setComponent(index: number, change: (component: FormComponent) => FormComponent | null) {
    setForm((current) => ({
      ...current,
      components: current.components.flatMap((component, position) => {
        if (position !== index) return [component];
        const next = change(component);
        return next && next.items.length > 0 ? [next] : [];
      }),
    }));
    setGroupOf(null);
  }

  function step(component: FormComponent, by: number): FormComponent {
    const value = parseAmount(component.quantity, 3) ?? 0;
    return { ...component, quantity: String(Math.max(1, Math.floor(value) + by)) };
  }

  function edit(offer: OfferDefinition) {
    setNotice("");
    setMessage("");
    setGroupOf(null);
    setForm({
      offerId: offer.offerId,
      name: offer.name,
      components: offer.components.map((component) => ({ quantity: String(component.quantity), items: component.items })),
      price: String(offer.price),
      maxPerSale: offer.maxPerSale ? String(offer.maxPerSale) : "",
      branchIds: offer.branches.map((branch) => branch.branchId),
      startDate: offer.startDate,
      endDate: offer.endDate,
      isActive: offer.isActive,
    });
    document.querySelector(".of-form")?.scrollIntoView({ block: "start", behavior: "smooth" });
  }

  async function run(action: () => Promise<OffersConfig>, done: string) {
    setBusy(true);
    setMessage("");
    setNotice("");
    try {
      const value = await action();
      setConfig(value);
      setNotice(done);
      return value;
    } catch (error) {
      setMessage((error as Error).message);
      return null;
    } finally {
      setBusy(false);
    }
  }

  async function save(event: FormEvent) {
    event.preventDefault();
    if (form.components.length === 0) { setMessage("أضف صنفاً واحداً على الأقل."); return; }
    const components = form.components.map((component) => ({ quantity: parseAmount(component.quantity, 3), itemIds: component.items.map((item) => item.itemId) }));
    if (components.some((component) => component.quantity === null)) { setMessage("أدخل كمية كل صنف (أكبر من صفر)."); return; }
    if (price === null) { setMessage("أدخل سعر العرض (أكبر من صفر)."); return; }
    const max = form.maxPerSale.trim() ? parseAmount(form.maxPerSale, 1) : null;
    if (form.maxPerSale.trim() && (max === null || !Number.isInteger(max))) { setMessage("أقصى عدد في الفاتورة عدد صحيح، أو اتركه فارغاً."); return; }
    if (form.endDate < form.startDate) { setMessage("تاريخ النهاية قبل تاريخ البداية."); return; }
    const saved = await run(() => client.save({
      offerId: form.offerId,
      name: form.name.trim() || autoName,
      price,
      components: components as { quantity: number; itemIds: string[] }[],
      branchIds: form.branchIds,
      maxPerSale: max,
      startDate: form.startDate,
      endDate: form.endDate,
      isActive: form.isActive,
    }), form.offerId ? "تم تعديل العرض. يصل شاشات البيع خلال دقائق." : "تم حفظ العرض. يعمل وحده في شاشات البيع خلال دقائق.");
    if (saved) reset(saved.today);
  }

  async function remove(offer: OfferDefinition) {
    if (!window.confirm(`حذف عرض «${offer.name}»؟ تقارير ما بيع منه تبقى.`)) return;
    if (await run(() => client.remove(offer.offerId), "تم حذف العرض.") && form.offerId === offer.offerId) reset();
  }

  function toggleBranch(id: string) {
    setForm((current) => ({ ...current, branchIds: current.branchIds.includes(id) ? current.branchIds.filter((entry) => entry !== id) : [...current.branchIds, id] }));
  }

  const today = config?.today ?? "";
  const live = (config?.offers ?? []).filter((offer) => offer.isActive && offer.endDate >= today);
  const old = (config?.offers ?? []).filter((offer) => !offer.isActive || offer.endDate < today);
  const card = (offer: OfferDefinition) => (
    <OfferCard key={offer.offerId} offer={offer} today={today} busy={busy} onEdit={() => edit(offer)} onRemove={() => void remove(offer)}
      onToggle={() => void run(() => client.setActive(offer.offerId, !offer.isActive), offer.isActive ? "أُوقف العرض." : "عاد العرض للعمل.")} />
  );

  return (
    <div className="st-layout">
      <form className="st-form st-panel of-form" onSubmit={(event) => void save(event)} aria-label="عرض جديد">
        <h3><Gift aria-hidden="true" />{form.offerId ? "تعديل العرض" : "عرض جديد"}</h3>
        <p className="st-muted">صنف واحد بكمية (مثل 3 بـ10)، أو عدة أصناف معاً بسعر واحد.</p>

        <div className="of-components" aria-label="أصناف العرض">
          {form.components.map((component, index) => (
            <div key={component.items[0]!.itemId} className="of-component">
              <div className="of-qty">
                <button type="button" aria-label="إنقاص الكمية" onClick={() => setComponent(index, (value) => step(value, -1))}><Minus aria-hidden="true" /></button>
                <input inputMode="decimal" value={component.quantity} aria-label={`كمية ${component.items[0]!.itemName || component.items[0]!.itemNumber}`} onChange={(event) => { const quantity = event.target.value; setComponent(index, (value) => ({ ...value, quantity })); }} />
                <button type="button" aria-label="زيادة الكمية" onClick={() => setComponent(index, (value) => step(value, 1))}><Plus aria-hidden="true" /></button>
              </div>
              <div className="of-items">
                {component.items.map((item, position) => (
                  <div key={item.itemId} className="of-item">
                    {position > 0 ? <em>أو</em> : null}
                    <span><b>{item.itemNumber}</b> {item.itemName || "صنف بدون اسم"}{item.price != null ? <small> · {money(item.price)} ₪</small> : null}</span>
                    <button type="button" aria-label={`إزالة ${item.itemName || item.itemNumber}`} onClick={() => setComponent(index, (value) => ({ ...value, items: value.items.filter((entry) => entry.itemId !== item.itemId) }))}><X aria-hidden="true" /></button>
                  </div>
                ))}
                {component.items.some((item) => item.weighed) ? <small className="of-note">يشمل ما يُوزن بالميزان. الكمية بوحدة هذا الصنف، والكسر مسموح (مثل 0.25).</small> : null}
                <button type="button" className={`of-group${groupOf === index ? " is-on" : ""}`} aria-pressed={groupOf === index} onClick={() => setGroupOf(groupOf === index ? null : index)}>
                  <CirclePlus aria-hidden="true" />{groupOf === index ? "اختر البديل من البحث" : "صنف بديل (أو)"}
                </button>
              </div>
            </div>
          ))}
          <div className="st-item">
            <span className="of-search-title">{groupOf !== null ? "ابحث عن الصنف البديل" : form.components.length === 0 ? "ابحث عن صنف العرض" : "أضف صنفاً آخر للحزمة"}</span>
            <div className="st-search">
              <ScanWrap onScan={setQuery} then="enter">
                <input value={query} onChange={(event) => setQuery(event.target.value)} onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); void search(); } }} placeholder="رقم أو اسم الصنف" aria-label="بحث الصنف" enterKeyHint="search" />
              </ScanWrap>
              <button type="button" className="ghost-button" onClick={() => void search()}><Search aria-hidden="true" />بحث</button>
            </div>
            {hits ? (
              <div className="st-hits" aria-label="نتائج البحث">
                {hits.length === 0 ? <p className="st-muted">لا توجد أصناف مطابقة.</p> : null}
                {hits.map((item) => (
                  <button key={item.itemId} type="button" onClick={() => pick(item)}><b>{item.itemNumber}</b><span>{item.itemName || "صنف بدون اسم"}{item.price != null ? ` · ${money(item.price)} ₪` : ""}</span></button>
                ))}
              </div>
            ) : null}
          </div>
        </div>

        <div className="st-dates">
          <label className="st-field">
            <span>سعر العرض (₪)</span>
            <input inputMode="decimal" autoComplete="off" value={form.price} onChange={(event) => { const value = event.target.value; setForm((current) => ({ ...current, price: value })); }} placeholder="0" aria-label="سعر العرض" />
          </label>
          <label className="st-field">
            <span>اسم العرض</span>
            <input value={form.name} maxLength={150} onChange={(event) => { const value = event.target.value; setForm((current) => ({ ...current, name: value })); }} placeholder={autoName || "يظهر للبائع والزبون"} aria-label="اسم العرض" />
          </label>
        </div>

        {figures.regular !== null ? (
          <div className="of-figures" role="status">
            <div><small>السعر العادي</small><b>{money(figures.regular)} ₪</b></div>
            {figures.saving !== null ? <div className={figures.saving > 0 ? "is-good" : "is-bad"}><small>توفير الزبون</small><b dir="ltr">{money(figures.saving)} ₪</b></div> : null}
            {figures.profit !== null ? <div className={figures.profit > 0 ? "is-good" : "is-bad"}><small>ربح الحزمة</small><b dir="ltr">{money(figures.profit)} ₪</b></div> : null}
          </div>
        ) : null}
        {figures.saving !== null && figures.saving <= 0 ? <p className="of-warning">{figures.saving === 0 ? "سعر العرض ليس أقل من السعر العادي: تُحسب الحزمة في الأهداف بلا خصم للزبون." : "سعر العرض ليس أقل من السعر العادي، فلن يُطبَّق في البيع (العرض لا يرفع السعر أبداً)."}</p> : null}
        {figures.profit !== null && figures.profit <= 0 ? <p className="of-warning">العرض بهذا السعر بلا ربح.</p> : null}

        <div className="st-dates">
          <label className="st-field"><span>من تاريخ</span><input type="date" value={form.startDate} onChange={(event) => { const value = event.target.value; setForm((current) => ({ ...current, startDate: value })); }} aria-label="تاريخ البداية" /></label>
          <label className="st-field"><span>إلى تاريخ</span><input type="date" value={form.endDate} min={form.startDate} onChange={(event) => { const value = event.target.value; setForm((current) => ({ ...current, endDate: value })); }} aria-label="تاريخ النهاية" /></label>
        </div>

        <div className="st-field">
          <span>الفروع</span>
          <div className="st-chips" aria-label="الفروع">
            <button type="button" aria-pressed={form.branchIds.length === 0} className={form.branchIds.length === 0 ? "is-on" : undefined} onClick={() => setForm((current) => ({ ...current, branchIds: [] }))}>كل الفروع</button>
            {(config?.branches ?? []).map((branch) => (
              <button key={branch.branchId} type="button" aria-pressed={form.branchIds.includes(branch.branchId)} className={form.branchIds.includes(branch.branchId) ? "is-on" : undefined} onClick={() => toggleBranch(branch.branchId)}>{branch.branchName}</button>
            ))}
          </div>
        </div>
        <label className="st-field">
          <span>أقصى عدد في الفاتورة الواحدة (اختياري)</span>
          <input inputMode="numeric" value={form.maxPerSale} onChange={(event) => { const value = event.target.value; setForm((current) => ({ ...current, maxPerSale: value })); }} placeholder="بلا حد" aria-label="أقصى عدد في الفاتورة" />
        </label>

        {message ? <p className="form-error" role="alert">{message}</p> : null}
        {notice ? <p className="st-notice" role="status">{notice}</p> : null}
        <div className="st-actions">
          {form.offerId ? <button type="button" className="ghost-button" onClick={() => reset()}>إلغاء التعديل</button> : null}
          <button type="submit" className="primary-button" disabled={busy || !config}>{form.offerId ? "حفظ التعديل" : "حفظ العرض"}</button>
        </div>
      </form>

      <div className="st-side">
        <section className="st-panel of-list" aria-label="العروض الحالية">
          <h3><CalendarRange aria-hidden="true" />العروض العاملة ({live.length})</h3>
          {!config && !message ? <WaitingText className="st-muted">جاري التحميل…</WaitingText> : null}
          {config && live.length === 0 ? <p className="st-muted">لا توجد عروض عاملة. أضف عرضاً من النموذج.</p> : null}
          {live.map(card)}
          {old.length > 0 ? <details className="st-past"><summary>موقوفة ومنتهية ({old.length})</summary>{old.map(card)}</details> : null}
        </section>
      </div>
    </div>
  );
}

function OfferCard({ offer, today, busy, onEdit, onToggle, onRemove }: { offer: OfferDefinition; today: string; busy: boolean; onEdit: () => void; onToggle: () => void; onRemove: () => void }) {
  const state = !offer.isActive ? "موقوف" : offer.endDate < today ? "منتهٍ" : offer.startDate > today ? "لم يبدأ" : null;
  const { profit } = offerFigures(offer.components, offer.price);
  return (
    <article className={`st-card of-card${state ? " is-upcoming" : ""}`}>
      <div className="st-card-main">
        <strong>{offer.name}</strong>
        <span>{offer.components.map(componentLabel).join(" + ")}</span>
        <span><b className="of-price">{money(offer.price)} ₪</b>{profit !== null ? ` · ربح ${money(profit)} ₪` : ""}{offer.maxPerSale ? ` · حتى ${offer.maxPerSale} بالفاتورة` : ""}</span>
        <span>{offer.branches.length ? offer.branches.map((branch) => branch.branchName).join("، ") : "كل الفروع"}{state ? ` · ${state}` : ""}</span>
        <small>{offer.startDate} ← {offer.endDate}</small>
      </div>
      <div className="st-card-tools">
        <button type="button" disabled={busy} aria-label={offer.isActive ? "إيقاف العرض" : "تشغيل العرض"} title={offer.isActive ? "إيقاف" : "تشغيل"} onClick={onToggle}><Power aria-hidden="true" /></button>
        <button type="button" disabled={busy} aria-label="تعديل العرض" title="تعديل" onClick={onEdit}><Pencil aria-hidden="true" /></button>
        <button type="button" disabled={busy} aria-label="حذف العرض" title="حذف" className="is-danger" onClick={onRemove}><Trash2 aria-hidden="true" /></button>
      </div>
    </article>
  );
}

function OffersPerformance({ client }: { client: Client }) {
  const today = useMemo(() => isoDate(new Date()), []);
  const [from, setFrom] = useState(() => addDays(today, -13));
  const [to, setTo] = useState(today);
  const [report, setReport] = useState<OffersReport | null>(null);
  const [message, setMessage] = useState("");

  const load = useCallback(async () => {
    setMessage("");
    try {
      setReport(await client.report(from, to));
    } catch (error) {
      setMessage((error as Error).message);
    }
  }, [client, from, to]);
  useEffect(() => { void load(); }, [load]);

  return (
    <>
      <FloatingFilters
        className="st-report-filters st-panel"
        active={false}
        summary=""
        resetKey={`${from}|${to}`}
        main={<>
          <label className="st-field"><span>من</span><input type="date" value={from} max={to} onChange={(event) => setFrom(event.target.value)} aria-label="من تاريخ" /></label>
          <label className="st-field"><span>إلى</span><input type="date" value={to} min={from} onChange={(event) => setTo(event.target.value)} aria-label="إلى تاريخ" /></label>
        </>}
      />
      {message ? <p className="form-error" role="alert">{message}</p> : null}
      {!report && !message ? <WaitingText className="st-muted">جاري التحميل…</WaitingText> : null}
      {report && report.offers.length === 0 ? <p className="st-muted">لا توجد عروض في هذه الفترة.</p> : null}
      {report?.offers.map((offer) => (
        <article key={offer.offerId} className="st-panel of-report">
          <h3><Gift aria-hidden="true" />{offer.total.name}{offer.price != null ? <small>{money(offer.price)} ₪</small> : null}</h3>
          <div className="st-summary">
            <div className="st-stat"><small>عدد العروض المبيوعة</small><strong>{offer.total.count}</strong><span>في {offer.total.invoices} فاتورة</span></div>
            <div className="st-stat"><small>المبيعات</small><strong>{money(offer.total.sales)} ₪</strong><span>خصم {money(offer.total.discount)} ₪</span></div>
            {offer.total.profit !== null ? <div className="st-stat is-done"><small>الربح</small><strong>{money(offer.total.profit)} ₪</strong><span>بعد خصم العرض</span></div> : null}
            {offer.total.rate !== null ? <div className="st-stat"><small>نسبة من أخذه</small><strong>{offer.total.rate}%</strong><span>من {offer.total.chances} فاتورة فيها صنف منه</span></div> : null}
          </div>
          <PerformanceTable title="البائع" rows={offer.sellers} profit={report.seeProfit} />
          <PerformanceTable title="الفرع" rows={offer.branches} profit={report.seeProfit} />
        </article>
      ))}
    </>
  );
}

function PerformanceTable({ title, rows, profit }: { title: string; rows: OfferReportLine[]; profit: boolean }) {
  if (rows.length === 0) return null;
  const sorted = [...rows].sort((left, right) => right.count - left.count || (right.rate ?? 0) - (left.rate ?? 0));
  return (
    <div className="st-table" role="table" aria-label={`العرض حسب ${title}`}>
      <div className="st-row of-row is-head" role="row">
        <span role="columnheader">{title}</span><span role="columnheader">العدد</span><span role="columnheader">المبيعات</span>
        <span role="columnheader">{profit ? "الربح" : "الخصم"}</span><span role="columnheader">نسبة من أخذه</span>
      </div>
      {sorted.map((row, index) => (
        <div key={`${row.name}-${index}`} className="st-row of-row" role="row">
          <span role="cell" data-label={title} className="st-row-label">{row.name ?? "—"}</span>
          <span role="cell" data-label="العدد">{row.count}</span>
          <span role="cell" data-label="المبيعات">{money(row.sales)} ₪</span>
          <span role="cell" data-label={profit ? "الربح" : "الخصم"}>{profit ? row.profit === null ? "—" : `${money(row.profit)} ₪` : `${money(row.discount)} ₪`}</span>
          <span role="cell" data-label="نسبة من أخذه">{row.rate === null ? "—" : `${row.rate}% (${row.invoices} من ${row.chances})`}</span>
        </div>
      ))}
    </div>
  );
}
