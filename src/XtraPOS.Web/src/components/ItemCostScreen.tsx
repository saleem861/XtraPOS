import { ArrowDown, ArrowUp, FileText, List, RotateCcw, Search, X } from "lucide-react";
import { useEffect, useMemo, useRef, useState } from "react";
import { createPortal } from "react-dom";
import {
  bySupplier,
  costChanges,
  createItemCostClient,
  EMPTY_COST_FILTERS,
  isSupply,
  summarize,
  visibleRows,
  type CostFilters,
  type CostInvoice,
  type CostItem,
  type CostRow,
  type CostSummary,
  type ItemCosts,
  type SupplierCost,
} from "../api/itemCosts";
import { isoDay } from "../api/paymentRegister";
import { PAYMENT_TEXT } from "../api/purchases";
import { formatDate, formatTime, periodText } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { DateInput } from "./DateInput";
import { FloatingFilters } from "./FloatingFilters";
import { ItemCostChart } from "./ItemCostChart";
import { ScanWrap } from "./ScanButton";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./employeeCashErrors.css";
import "./purchases.css";
import "./itemCost.css";

const money = (value: number | null | undefined) =>
  value === null || value === undefined ? "—" : value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 });
const qty = (value: number) => value.toLocaleString("en-US", { maximumFractionDigits: 4 });
const errorText = (cause: unknown, fallback: string) => (cause instanceof Error && cause.message ? cause.message : fallback);

/** أسطر تُرسم أولاً، والباقي بزر «عرض المزيد». */
const PAGE = 100;

type Tab = "supplies" | "suppliers" | "chart";

/**
 * «الأصناف ← تكلفة صنف» (المالك 30 ديسمبر 2026): رقم الصنف أو اسمه، فتظهر كل توريداته الأحدث أولاً:
 * التاجر والكمية والتكلفة، و«عرض الفاتورة» في كل سطر. «مطابقة» (مفعّلة): الرقم المكتوب نفسه لا الأرقام الشبيهة.
 */
export function ItemCostScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createItemCostClient(session), [session]);
  const [text, setText] = useState("");
  const [exact, setExact] = useState(true);
  const [filters, setFilters] = useState<CostFilters>(EMPTY_COST_FILTERS);
  const [items, setItems] = useState<CostItem[] | null>(null);
  const [data, setData] = useState<ItemCosts | null>(null);
  const [busy, setBusy] = useState("");
  const [error, setError] = useState("");
  const [tab, setTab] = useState<Tab>("supplies");
  const [limit, setLimit] = useState(PAGE);
  const [invoice, setInvoice] = useState<CostRow | null>(null);
  const request = useRef(0);
  const input = useRef<HTMLInputElement>(null);

  async function open(item: CostItem, id = ++request.current) {
    setBusy("جاري تحميل التكاليف…");
    setError("");
    try {
      const result = await client.costs(item);
      if (request.current !== id) return;
      setData(result);
      setFilters(EMPTY_COST_FILTERS);
      setTab("supplies");
      setLimit(PAGE);
    } catch (cause) {
      if (request.current === id) setError(errorText(cause, "تعذر تحميل تكاليف الصنف."));
    } finally {
      if (request.current === id) setBusy("");
    }
  }

  async function search(exactly = exact) {
    if (!text.trim()) { input.current?.focus(); return; }
    const id = ++request.current;
    setBusy("جاري البحث…");
    setError("");
    try {
      const found = await client.search(text, exactly);
      if (request.current !== id) return;
      setItems(found.items);
      setData(null);
      if (found.items.length === 1) { await open(found.items[0], id); return; }
      setBusy("");
    } catch (cause) {
      if (request.current !== id) return;
      setBusy("");
      setError(errorText(cause, "تعذر البحث عن الصنف."));
    }
  }

  function changeExact(next: boolean) {
    setExact(next);
    if (items) void search(next);
  }

  const change = (patch: Partial<CostFilters>) => { setFilters((current) => ({ ...current, ...patch })); setLimit(PAGE); };

  const today = isoDay();
  const rows = useMemo(() => visibleRows(data?.rows ?? [], filters), [data, filters]);
  const summary = useMemo(() => summarize(rows), [rows]);
  const changes = useMemo(() => costChanges(rows), [rows]);
  const suppliers = useMemo(() => bySupplier(rows, today), [rows, today]);
  const supplierNames = useMemo(() => [...new Set((data?.rows ?? []).map((row) => row.supplierName))].sort((a, b) => a.localeCompare(b, "ar")), [data]);
  const hasUnits = data?.rows.some((row) => row.otherUnit) ?? false;
  const filtering = JSON.stringify(filters) !== JSON.stringify(EMPTY_COST_FILTERS);

  function period(months: number | null) {
    if (months === null) { change({ from: "", to: "" }); return; }
    const start = new Date();
    start.setMonth(start.getMonth() - months);
    change({ from: isoDay(start), to: "" });
  }

  return (
    <section className="new-customer sales-review cash-errors item-cost" dir="rtl" aria-label="تكلفة صنف">
      <ScreenHeader title="تكلفة صنف" onBack={onBack} />
      <div className="cash-errors-body">
        <FloatingFilters
          className="cash-errors-filters"
          active={filtering}
          summary={[periodText(filters.from, filters.to, today), filters.supplier].filter(Boolean).join(" · ")}
          resetKey={`${data?.itemNumber ?? ""}|${JSON.stringify(filters)}`}
          onSubmit={() => void search()}
          main={
            <div className="item-cost-search">
              <label className="item-cost-text">
                <span>رقم الصنف أو اسمه</span>
                <ScanWrap onScan={setText} then="submit">
                  <input
                    ref={input}
                    autoFocus
                    type="search"
                    enterKeyHint="search"
                    autoComplete="off"
                    placeholder="اكتب رقم الصنف أو اسمه"
                    value={text}
                    onChange={(event) => setText(event.target.value)}
                    onFocus={(event) => event.currentTarget.select()}
                  />
                </ScanWrap>
              </label>
              <label className="item-cost-exact" title="الرقم المكتوب نفسه، لا الأرقام الشبيهة">
                <input type="checkbox" checked={exact} onChange={(event) => changeExact(event.target.checked)} />
                مطابقة
              </label>
              <button type="submit" className="item-cost-go"><Search aria-hidden="true" />بحث</button>
            </div>
          }
        >
          <label>التاجر
            <select value={filters.supplier} disabled={!data} onChange={(event) => change({ supplier: event.target.value })}>
              <option value="">كل التجار</option>
              {supplierNames.map((name) => <option key={name} value={name}>{name}</option>)}
            </select>
          </label>
          <label>الترتيب
            <select value={filters.sort} disabled={!data} onChange={(event) => change({ sort: event.target.value as CostFilters["sort"] })}>
              <option value="date">الأحدث تاريخاً</option>
              <option value="invoice">رقم الفاتورة تنازلياً</option>
            </select>
          </label>
          <label>من<DateInput value={filters.from} disabled={!data} onChange={(event) => change({ from: event.target.value })} /></label>
          <label>إلى<DateInput value={filters.to} disabled={!data} onChange={(event) => change({ to: event.target.value })} /></label>
          {hasUnits ? (
            <label className="item-cost-units">
              <input type="checkbox" checked={filters.units} onChange={(event) => change({ units: event.target.checked })} />
              مع العلبة والكرتونة
            </label>
          ) : null}
          <div className="cash-errors-presets floating-wide">
            <button type="button" disabled={!data} onClick={() => period(3)}>آخر 3 أشهر</button>
            <button type="button" disabled={!data} onClick={() => period(12)}>آخر سنة</button>
            <button type="button" disabled={!data} onClick={() => period(null)}>كل الفترات</button>
            <button type="button" disabled={!filtering} onClick={() => change(EMPTY_COST_FILTERS)}><RotateCcw aria-hidden="true" />مسح الفلاتر</button>
          </div>
        </FloatingFilters>

        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {busy && !data ? <Waiting label={busy} /> : null}

        {!busy && !error && !items ? (
          <p className="item-cost-hint"><Search aria-hidden="true" />اكتب رقم الصنف أو اسمه لترى كل تكاليفه: من أي تاجر، ومتى، وكم كمية.</p>
        ) : null}
        {!busy && !error && items?.length === 0 ? (
          <div className="item-cost-hint">
            <span>{exact ? `لا يوجد صنف مطابق لـ «${text.trim()}».` : "لا يوجد صنف بهذا الرقم أو الاسم."}</span>
            {exact ? <button type="button" onClick={() => changeExact(false)}>ابحث في الأرقام الشبيهة</button> : null}
          </div>
        ) : null}

        {!data && !busy && items && items.length > 1 ? (
          <div className="item-cost-pick">
            <h2>اختر الصنف ({items.length === 60 ? "أول 60" : items.length})</h2>
            <ul aria-label="الأصناف">
              {items.map((item) => (
                <li key={item.itemId ?? item.itemNumber}>
                  <button type="button" onClick={() => void open(item)}>
                    <b dir="ltr">{item.itemNumber}</b>
                    <span>{item.itemName}</span>
                    {item.isActive ? null : <small>{item.itemId ? "موقوف" : "من النظام القديم"}</small>}
                  </button>
                </li>
              ))}
            </ul>
          </div>
        ) : null}

        {data ? (
          <div className="item-cost-result">
            {busy ? <Waiting variant="overlay" label={busy} /> : null}
            <header className="item-cost-item">
              <div>
                <h2>{data.itemName}</h2>
                <p>رقم الصنف <b dir="ltr">{data.itemNumber}</b></p>
              </div>
              {items && items.length > 1 ? <button type="button" onClick={() => setData(null)}><List aria-hidden="true" />باقي النتائج ({items.length - 1})</button> : null}
            </header>
            {data.centralAvailable ? null : <p className="cash-errors-notice">المركز غير متاح الآن: تظهر فواتير هذا الجهاز فقط.</p>}
            {data.truncated ? <p className="cash-errors-notice">تظهر أحدث {data.rows.length} توريد فقط.</p> : null}

            <SummaryCards summary={summary} change={summary.last ? changes.get(summary.last.lineId) : undefined} data={data} />

            <div className="cash-errors-tabs" role="tablist" aria-label="طريقة العرض">
              {([["supplies", `التوريدات (${rows.length})`], ["suppliers", `حسب التاجر (${suppliers.length})`], ["chart", "حركة التكلفة"]] as [Tab, string][]).map(([key, label]) => (
                <button key={key} type="button" role="tab" aria-selected={tab === key} className={tab === key ? "is-selected" : undefined} onClick={() => setTab(key)}>{label}</button>
              ))}
            </div>

            {rows.length === 0 ? (
              <p className="item-cost-hint">{data.rows.length === 0 ? "لا توجد فاتورة شراء مثبّتة لهذا الصنف." : "لا توجد توريدات بهذه الفلاتر."}</p>
            ) : tab === "supplies" ? (
              <>
                <SuppliesTable rows={rows.slice(0, limit)} changes={changes} onInvoice={setInvoice} />
                <SupplyCards rows={rows.slice(0, limit)} changes={changes} onInvoice={setInvoice} />
                {rows.length > limit ? <button type="button" className="item-cost-more" onClick={() => setLimit(limit + PAGE)}>عرض المزيد (باقي {rows.length - limit})</button> : null}
              </>
            ) : tab === "suppliers" ? (
              <Suppliers list={suppliers} onPick={(supplier) => { change({ supplier }); setTab("supplies"); }} />
            ) : (
              <ItemCostChart rows={rows.filter(isSupply)} />
            )}
          </div>
        ) : null}
      </div>
      {invoice ? <InvoiceDialog row={invoice} load={client.invoice} onClose={() => setInvoice(null)} /> : null}
    </section>
  );
}

function Change({ value }: { value: number | undefined }) {
  if (value === undefined) return <span className="item-cost-change">—</span>;
  if (value === 0) return <span className="item-cost-change">بلا تغيير</span>;
  const up = value > 0;
  return (
    <span className={up ? "item-cost-change is-up" : "item-cost-change is-down"}>
      {up ? <ArrowUp aria-hidden="true" /> : <ArrowDown aria-hidden="true" />}
      {up ? "ارتفعت" : "انخفضت"} <b dir="ltr">{money(Math.abs(value))}</b>
    </span>
  );
}

function SummaryCards({ summary, change, data }: { summary: CostSummary; change: number | undefined; data: ItemCosts }) {
  const source = (row: CostRow | null) => (row ? `${row.supplierName} · ${formatDate(row.invoiceDate)}` : "");
  return (
    <div className="cash-errors-cards" role="group" aria-label="ملخص التكلفة">
      <article className="is-net">
        <span>آخر تكلفة</span><strong>{money(summary.last?.unitCost)}</strong>
        <small>{source(summary.last)}</small>
        {change ? <Change value={change} /> : null}
      </article>
      <article><span>أقل تكلفة</span><strong>{money(summary.lowest?.unitCost)}</strong><small>{source(summary.lowest)}</small></article>
      <article><span>أعلى تكلفة</span><strong>{money(summary.highest?.unitCost)}</strong><small>{source(summary.highest)}</small></article>
      <article><span>متوسط التكلفة</span><strong>{money(summary.average)}</strong><small>حسب الكميات الواردة</small></article>
      <article><span>الكمية الواردة</span><strong>{qty(summary.quantity)}</strong><small>في {summary.supplies} توريد</small></article>
      <article><span>التكلفة في بطاقة الصنف</span><strong>{money(data.item?.currentCost)}</strong><small>سعر البيع {money(data.item?.salePrice)}</small></article>
    </div>
  );
}

interface RowsProps {
  rows: CostRow[];
  changes: Map<string, number>;
  onInvoice: (row: CostRow) => void;
}

const boughtText = (row: CostRow) => `${qty(row.boughtQuantity)} × ${row.boughtItemName} بتكلفة ${money(row.boughtUnitCost)}`;

function Badges({ row }: { row: CostRow }) {
  return (
    <>
      {row.quantity < 0 ? <span className="item-cost-badge is-return">مرتجع للتاجر</span> : null}
      {row.quantity > 0 && row.unitCost === 0 ? <span className="item-cost-badge">بلا تكلفة</span> : null}
      {row.legacy ? <span className="item-cost-badge">النظام القديم</span> : null}
    </>
  );
}

function SuppliesTable({ rows, changes, onInvoice }: RowsProps) {
  return (
    <div className="cash-errors-table item-cost-table">
      <table>
        <thead>
          <tr>
            <th>التاريخ والوقت</th>
            <th>رقم الفاتورة</th>
            <th>التاجر</th>
            <th>الكمية</th>
            <th>التكلفة</th>
            <th>عن التوريد السابق</th>
            <th>الإجمالي</th>
            <th>الفرع</th>
            <th aria-label="الفاتورة" />
          </tr>
        </thead>
        <tbody>
          {rows.map((row) => (
            <tr key={row.lineId} className={row.quantity < 0 ? "is-return" : undefined} onClick={() => onInvoice(row)}>
              <td className="item-cost-date">{formatDate(row.invoiceDate)}<small className="cash-errors-sub">{formatTime(row.createdAt)}</small></td>
              <td><b>{row.invoiceNumber}</b>{row.supplierInvoiceNumber ? <small className="cash-errors-sub">فاتورة التاجر {row.supplierInvoiceNumber}</small> : null}</td>
              <td className="item-cost-supplier">{row.supplierName} <Badges row={row} />{row.otherUnit ? <small className="cash-errors-sub">{boughtText(row)}</small> : null}</td>
              <td className="cash-errors-amount">{qty(row.quantity)}</td>
              <td className="cash-errors-amount item-cost-value">{money(row.unitCost)}</td>
              <td>{isSupply(row) ? <Change value={changes.get(row.lineId)} /> : "—"}</td>
              <td className="cash-errors-amount">{money(row.lineTotal)}</td>
              <td>{row.branchName ?? "—"}</td>
              <td>
                <button type="button" className="cash-errors-row-action" aria-label={`عرض الفاتورة ${row.invoiceNumber}`} onClick={(event) => { event.stopPropagation(); onInvoice(row); }}>
                  <FileText aria-hidden="true" />عرض الفاتورة
                </button>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

/** على الموبايل والشاشات الضيقة: بطاقة لكل توريد. */
function SupplyCards({ rows, changes, onInvoice }: RowsProps) {
  return (
    <ul className="item-cost-list" aria-label="التوريدات">
      {rows.map((row) => (
        <li key={row.lineId} className={row.quantity < 0 ? "is-return" : undefined}>
          <div className="item-cost-line"><b className="item-cost-supplier">{row.supplierName}</b><b className="item-cost-value" dir="ltr">{money(row.unitCost)}</b></div>
          <div className="item-cost-line"><span>{formatDate(row.invoiceDate)} · {formatTime(row.createdAt)}</span>{isSupply(row) ? <Change value={changes.get(row.lineId)} /> : null}</div>
          <div className="item-cost-line"><span>الكمية <b dir="ltr">{qty(row.quantity)}</b></span><span>الإجمالي <b dir="ltr">{money(row.lineTotal)}</b></span></div>
          {row.otherUnit ? <small>{boughtText(row)}</small> : null}
          <div className="item-cost-line">
            <small>
              فاتورة {row.invoiceNumber}{row.supplierInvoiceNumber ? ` · فاتورة التاجر ${row.supplierInvoiceNumber}` : ""}{row.branchName ? ` · ${row.branchName}` : ""} <Badges row={row} />
            </small>
            <button type="button" className="cash-errors-row-action" aria-label={`عرض الفاتورة ${row.invoiceNumber}`} onClick={() => onInvoice(row)}><FileText aria-hidden="true" />عرض الفاتورة</button>
          </div>
        </li>
      ))}
    </ul>
  );
}

function Suppliers({ list, onPick }: { list: SupplierCost[]; onPick: (supplier: string) => void }) {
  return (
    <ul className="item-cost-suppliers" aria-label="التجار">
      {list.map((entry) => (
        <li key={entry.supplier}>
          <button type="button" onClick={() => onPick(entry.supplier)}>
            <span className="item-cost-line">
              <b className="item-cost-supplier">{entry.supplier}</b>
              {entry.cheapest ? <span className="item-cost-badge is-best">الأرخص حالياً</span> : null}
            </span>
            <span className="item-cost-line"><span>آخر تكلفة</span><b className="item-cost-value" dir="ltr">{money(entry.last?.unitCost)}</b></span>
            <span className="item-cost-line"><span>آخر توريد</span><b>{formatDate(entry.last?.invoiceDate)}</b></span>
            <span className="item-cost-line"><span>الأقل / المتوسط</span><b dir="ltr">{money(entry.lowest?.unitCost)} / {money(entry.average)}</b></span>
            <span className="item-cost-line"><span>الكمية</span><b>{qty(entry.quantity)} في {entry.supplies} توريد</b></span>
          </button>
        </li>
      ))}
    </ul>
  );
}

function InvoiceDialog({ row, load, onClose }: { row: CostRow; load: (invoiceId: string) => Promise<CostInvoice>; onClose: () => void }) {
  const [invoice, setInvoice] = useState<CostInvoice | null>(null);
  const [error, setError] = useState("");
  const close = useRef(onClose);
  useEffect(() => { close.current = onClose; });

  useEffect(() => {
    let alive = true;
    load(row.invoiceId)
      .then((result) => { if (alive) setInvoice(result); })
      .catch((cause) => { if (alive) setError(errorText(cause, "تعذر تحميل الفاتورة.")); });
    const onKey = (event: KeyboardEvent) => { if (event.key === "Escape") close.current(); };
    window.addEventListener("keydown", onKey);
    return () => { alive = false; window.removeEventListener("keydown", onKey); };
    // تُحمَّل مرة لكل فاتورة.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [row.invoiceId]);

  const details: [string, string | null | undefined][] = invoice ? [
    ["التاجر", invoice.supplierName],
    ["فاتورة التاجر", invoice.supplierInvoiceNumber],
    ["التاريخ", `${formatDate(invoice.invoiceDate)} ${formatTime(invoice.createdAt)}`],
    ["طريقة الدفع", PAYMENT_TEXT[invoice.paymentMethod] ?? invoice.paymentMethod],
    ["الفرع", invoice.branchName],
    ["ثبّتها", invoice.userName],
    ["ملاحظات", invoice.notes],
  ] : [];

  // خارج مساحة العمل حتى لا يغطي هيدر البرنامج أعلى الفاتورة.
  return createPortal(
    <div className="purchase-dialog-backdrop return-peek-backdrop" role="presentation" onClick={(event) => { if (event.target === event.currentTarget) onClose(); }}>
      <div className="purchase-dialog return-peek item-cost-invoice" role="dialog" aria-modal="true" aria-label="عرض الفاتورة">
        <header>
          <h3>فاتورة شراء رقم {row.invoiceNumber}</h3>
          <button type="button" aria-label="إغلاق النافذة" onClick={onClose}><X aria-hidden="true" /></button>
        </header>
        {!invoice && !error ? <Waiting label="جاري تحميل الفاتورة…" /> : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {invoice ? (
          <>
            <dl>
              {details.filter(([, value]) => value).map(([label, value]) => <div key={label}><dt>{label}</dt><dd>{value}</dd></div>)}
            </dl>
            <div className="return-peek-lines">
              <table>
                <thead><tr><th>الصنف</th><th>الكمية</th><th>التكلفة</th><th>الإجمالي</th></tr></thead>
                <tbody>
                  {invoice.lines.map((line) => (
                    <tr key={line.lineId} className={line.lineId === row.lineId ? "is-highlight" : undefined}>
                      <td><strong dir="ltr">{line.itemNumber}</strong> {line.itemName}</td>
                      <td>{qty(line.quantity)}</td>
                      <td>{money(line.unitCost)}</td>
                      <td>{money(line.lineTotal)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
            <p className="item-cost-total"><span>المجموع · {invoice.lines.length} صنف</span><strong dir="ltr">{money(invoice.totalCost)}</strong></p>
          </>
        ) : null}
        <div className="purchase-dialog-actions"><button type="button" onClick={onClose}>إغلاق</button></div>
      </div>
    </div>,
    document.body,
  );
}
