import { Eye, FileSpreadsheet, RefreshCw, RotateCcw } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  createPaymentRegisterClient,
  defaultRegisterFilters,
  isCheque,
  isoDay,
  KIND_TEXT,
  methodText,
  registerQuery,
  registerState,
  STATE_TEXT,
  type PaymentRegister,
  type RegisterFilters,
  type RegisterItem,
  type RegisterSummary,
} from "../api/paymentRegister";
import { createSupplierPaymentClient } from "../api/supplierPayments";
import { formatDate, formatTime, periodText } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { PaymentImage } from "./ChequeImage";
import { DateInput } from "./DateInput";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./employeeCashErrors.css";
import "./purchases.css";
import "./paymentRegister.css";

const money = (value: number) => value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });

const KIND_FILTERS: { value: RegisterFilters["kind"]; label: string }[] = [
  { value: "", label: "الكل" },
  { value: "External", label: "المدفوع خارج الشركة" },
  { value: "Supplier", label: "التجار" },
  { value: "Expense", label: "النفقات" },
  { value: "Refund", label: "مرتجعات الزبائن" },
  { value: "Internal", label: "الحركات الداخلية" },
  { value: "Budget", label: "الميزانيات" },
  { value: "Transfer", label: "تحويلات النقاط" },
];

const METHOD_FILTERS: { value: RegisterFilters["method"]; label: string }[] = [
  { value: "", label: "كل الطرق" },
  { value: "Cash", label: "نقدي" },
  { value: "Cheque", label: "شيك" },
  { value: "ExternalCheque", label: "شيك خارجي" },
];

function invoicesText(item: RegisterItem): string {
  return item.invoices.length === 0
    ? "على الحساب"
    : item.invoices.map((line) => `${line.invoiceNumber ?? "؟"} (${money(line.amount)})`).join("، ");
}

/** سطر الشيك تحت الطريقة: الرقم والبنك والاستحقاق. */
function chequeText(item: RegisterItem): string {
  return [item.chequeNumber, item.bankName, item.dueDate ? `يستحق ${formatDate(item.dueDate)}` : ""].filter(Boolean).join(" · ");
}

function StateChip({ item }: { item: RegisterItem }) {
  const state = registerState(item);
  return <span className={`payment-register-state is-${state}`}>{STATE_TEXT[state]}</span>;
}

function KindChip({ item }: { item: RegisterItem }) {
  return <span className={`payment-register-kind is-${item.kind.toLowerCase()}`}>{KIND_TEXT[item.kind]}</span>;
}

/**
 * «الفواتير والتجار ← الدفعات»: كل ما دُفع من الشركة في سجل واحد، لأي جهة: دفعات التجار (نقدي وشيك وشيك خارجي)
 * والنفقات ومرتجعات الزبائن، ومعها الميزانيات وتحويلات النقاط معروضة خارج الإجمالي. قراءة وتصدير فقط.
 */
export function PaymentRegisterScreen({ session, initialFilters, onOpenSupplier, onBack }: {
  session: DeviceSession;
  /** فلاتر الشاشة قبل فتح كشف تاجر منها، فتعود كما كانت. */
  initialFilters?: RegisterFilters;
  onOpenSupplier: (supplier: string, filters: RegisterFilters) => void;
  onBack: () => void;
}) {
  const client = useMemo(() => createPaymentRegisterClient(session), [session]);
  const [filters, setFilters] = useState<RegisterFilters>(() => initialFilters ?? defaultRegisterFilters());
  const [data, setData] = useState<PaymentRegister | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [shown, setShown] = useState<RegisterItem | null>(null);
  const [exporting, setExporting] = useState(false);
  const request = useRef(0);
  const query = registerQuery(filters).toString();

  const load = useCallback(async (next: RegisterFilters) => {
    const id = ++request.current;
    setLoading(true);
    setError("");
    try {
      const result = await client.list(next);
      if (request.current === id) setData(result);
    } catch (caught) {
      if (request.current === id) setError(caught instanceof Error ? caught.message : "تعذر تحميل الدفعات.");
    } finally {
      if (request.current === id) setLoading(false);
    }
  }, [client]);

  const latest = useRef(filters);
  latest.current = filters;
  const first = useRef(true);
  useEffect(() => {
    // الفتح يُحمّل فوراً، والكتابة في الخانات تنتظر توقفها.
    const timer = window.setTimeout(() => void load(latest.current), first.current ? 0 : 350);
    first.current = false;
    return () => window.clearTimeout(timer);
  }, [query, load]);

  const change = (patch: Partial<RegisterFilters>) => setFilters((current) => ({ ...current, ...patch }));

  function chooseMethod(method: RegisterFilters["method"]) {
    // النقدي لا رقم له ولا بنك ولا استحقاق: تُمسح فلاتر الشيك فلا تُخفي النتائج.
    change(method === "Cash" ? { method, cheque: "", bank: "", due: "", dateBy: "" } : { method });
  }

  function period(preset: "today" | "month" | "lastMonth" | "nextDue") {
    const now = new Date();
    if (preset === "today") change({ from: isoDay(now), to: isoDay(now) });
    if (preset === "month") change({ from: `${isoDay(now).slice(0, 8)}01`, to: isoDay(now) });
    if (preset === "lastMonth") {
      change({ from: isoDay(new Date(now.getFullYear(), now.getMonth() - 1, 1)), to: isoDay(new Date(now.getFullYear(), now.getMonth(), 0)) });
    }
    if (preset === "nextDue") {
      const end = new Date(now);
      end.setDate(end.getDate() + 30);
      change({ dateBy: "Due", from: isoDay(now), to: isoDay(end), status: "Active", method: filters.method === "Cash" ? "" : filters.method });
    }
  }

  async function exportExcel() {
    setExporting(true);
    setError("");
    try {
      const file = await client.exportExcel(filters);
      const link = document.createElement("a");
      link.href = URL.createObjectURL(file.blob);
      link.download = file.fileName;
      link.click();
      URL.revokeObjectURL(link.href);
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر التصدير.");
    } finally {
      setExporting(false);
    }
  }

  const base = defaultRegisterFilters();
  const filtering = registerQuery(base).toString() !== query;
  const everyPeriod = !!filters.cheque.trim();
  const summaryText = [
    everyPeriod ? "كل الفترات" : `${filters.dateBy === "Due" ? "استحقاق " : ""}${periodText(filters.from, filters.to, isoDay())}`,
    filters.kind ? KIND_FILTERS.find((item) => item.value === filters.kind)?.label : "",
    everyPeriod ? `شيك ${filters.cheque.trim()}` : "",
    filters.bank,
    filters.branch,
    filters.search.trim(),
  ].filter(Boolean).join(" · ");
  const cash = filters.method === "Cash";
  const items = data?.items ?? [];

  return (
    <section className="new-customer sales-review cash-errors payment-register" dir="rtl" aria-label="الدفعات">
      <ScreenHeader title="الدفعات" onBack={onBack} />
      <div className="cash-errors-body">
        <FloatingFilters
          className="cash-errors-filters"
          active={filtering}
          summary={summaryText}
          resetKey={query}
          onSubmit={() => void load(filters)}
          main={<>
            <label>طريقة الدفع
              <select value={filters.method} onChange={(event) => chooseMethod(event.target.value as RegisterFilters["method"])}>
                {METHOD_FILTERS.map((item) => <option key={item.value} value={item.value}>{item.label}</option>)}
              </select>
            </label>
            <label>رقم الشيك
              <input value={filters.cheque} disabled={cash} inputMode="numeric" autoComplete="off" placeholder="فارغ = الكل" onChange={(event) => change({ cheque: event.target.value })} />
            </label>
          </>}
        >
          <label>المدفوع له
            <input value={filters.search} autoComplete="off" placeholder="اسم أو رقم فاتورة" onChange={(event) => change({ search: event.target.value })} />
          </label>
          <label>النوع
            <select value={filters.kind} onChange={(event) => change({ kind: event.target.value as RegisterFilters["kind"] })}>
              {KIND_FILTERS.map((item) => <option key={item.value} value={item.value}>{item.label}</option>)}
            </select>
          </label>
          <label>الفترة حسب
            <select value={filters.dateBy} disabled={cash || everyPeriod} onChange={(event) => change({ dateBy: event.target.value as RegisterFilters["dateBy"] })}>
              <option value="">تاريخ الدفع</option>
              <option value="Due">استحقاق الشيك</option>
            </select>
          </label>
          <label>الحالة
            <select value={filters.status} onChange={(event) => change({ status: event.target.value as RegisterFilters["status"] })}>
              <option value="">الكل</option>
              <option value="Active">فعّالة</option>
              <option value="Cancelled">ملغاة</option>
            </select>
          </label>
          <label className="payment-register-half">من<DateInput value={filters.from} disabled={everyPeriod} onChange={(event) => change({ from: event.target.value })} /></label>
          <label className="payment-register-half">إلى<DateInput value={filters.to} disabled={everyPeriod} onChange={(event) => change({ to: event.target.value })} /></label>
          <div className="cash-errors-presets floating-wide">
            <button type="button" disabled={everyPeriod} onClick={() => period("today")}>اليوم</button>
            <button type="button" disabled={everyPeriod} onClick={() => period("month")}>هذا الشهر</button>
            <button type="button" disabled={everyPeriod} onClick={() => period("lastMonth")}>الشهر الماضي</button>
            <button type="button" disabled={everyPeriod} onClick={() => period("nextDue")}>شيكات 30 يوماً</button>
          </div>
          <label>البنك
            <select value={filters.bank} disabled={cash} onChange={(event) => change({ bank: event.target.value })}>
              <option value="">كل البنوك</option>
              {withChosen(data?.options.banks, filters.bank).map((name) => <option key={name} value={name}>{name}</option>)}
            </select>
          </label>
          <label>استحقاق الشيك
            <select value={filters.due} disabled={cash} onChange={(event) => change({ due: event.target.value as RegisterFilters["due"] })}>
              <option value="">الكل</option>
              <option value="Upcoming">لم يستحق بعد</option>
              <option value="Passed">مستحق</option>
            </select>
          </label>
          <label>الفرع
            <select value={filters.branch} onChange={(event) => change({ branch: event.target.value, point: "" })}>
              <option value="">كل الفروع</option>
              {withChosen(data?.options.branches, filters.branch).map((name) => <option key={name} value={name}>{name}</option>)}
            </select>
          </label>
          <label>النقطة
            <select value={filters.point} onChange={(event) => change({ point: event.target.value })}>
              <option value="">كل النقاط</option>
              {withChosen(data?.options.points, filters.point).filter((name) => !filters.branch || name.startsWith(`${filters.branch} — `)).map((name) => <option key={name} value={name}>{name}</option>)}
            </select>
          </label>
          <label className="payment-register-half payment-register-amount">المبلغ من<input value={filters.min} inputMode="decimal" autoComplete="off" onChange={(event) => change({ min: event.target.value })} /></label>
          <label className="payment-register-half payment-register-amount">المبلغ إلى<input value={filters.max} inputMode="decimal" autoComplete="off" onChange={(event) => change({ max: event.target.value })} /></label>
          <label>نفّذها
            <select value={filters.user} onChange={(event) => change({ user: event.target.value })}>
              <option value="">الجميع</option>
              {withChosen(data?.options.users, filters.user).map((name) => <option key={name} value={name}>{name}</option>)}
            </select>
          </label>
          <div className="cash-errors-tools floating-wide">
            <button type="button" onClick={() => void load(filters)}><RefreshCw aria-hidden="true" />تحديث</button>
            <button type="button" disabled={!filtering} onClick={() => setFilters(defaultRegisterFilters())}><RotateCcw aria-hidden="true" />مسح الفلاتر</button>
            <button type="button" className="is-excel" disabled={exporting} onClick={() => void exportExcel()}><FileSpreadsheet aria-hidden="true" />Excel</button>
          </div>
        </FloatingFilters>

        {everyPeriod ? <p className="cash-errors-notice">البحث برقم الشيك يشمل كل الفترات.</p> : null}
        {data && data.scope !== "all" ? (
          <p className="cash-errors-notice">{data.scope === "branch" ? "تظهر دفعات التجار كلها، وباقي الأنواع لفرعك فقط." : "تظهر دفعات التجار فقط. باقي الأنواع للمدير والمشرف."}</p>
        ) : null}
        {data?.truncated ? (
          <p className="cash-errors-notice">
            {data.totalsComplete ? `تظهر أحدث ${items.length} من ${data.total} دفعة، والإجماليات لها كلها.` : "الفترة كبيرة ولم تُقرأ كلها، فالإجماليات ناقصة. ضيّق الفترة."}
          </p>
        ) : null}
        {data ? <SummaryCards summary={data.summary} /> : null}

        <div className="cash-errors-results" style={{ position: "relative" }}>
          {error ? <p className="form-error" role="alert">{error}</p> : null}
          {loading ? <Waiting variant={data ? "overlay" : "block"} label="جاري تحميل الدفعات…" /> : null}
          {data ? <RegisterTable items={items} onShow={setShown} /> : null}
          {data ? <RegisterCards items={items} onShow={setShown} /> : null}
        </div>
      </div>
      {shown ? (
        <PaymentDialog
          item={shown}
          session={session}
          onOpenSupplier={() => onOpenSupplier(shown.party, filters)}
          onClose={() => setShown(null)}
        />
      ) : null}
    </section>
  );
}

/** الخيار المختار يبقى في القائمة حتى لو لم يعد في نتائج الفترة. */
function withChosen(options: string[] | undefined, chosen: string): string[] {
  const list = options ?? [];
  return !chosen || list.includes(chosen) ? list : [chosen, ...list];
}

function SummaryCards({ summary }: { summary: RegisterSummary }) {
  return (
    <div className="cash-errors-cards" role="group" aria-label="الإجماليات">
      <article className="is-net"><span>إجمالي المدفوع</span><strong>{money(summary.total)}</strong></article>
      <article><span>نقدي</span><strong>{money(summary.cash)}</strong></article>
      <article><span>شيكات</span><strong>{money(summary.cheques)}</strong></article>
      <article><span>شيكات خارجية</span><strong>{money(summary.externalCheques)}</strong></article>
      <article className="is-upcoming"><span>شيكات لم تستحق</span><strong>{money(summary.upcoming)}</strong><small>{summary.upcomingCount} شيك، ضمن المدفوع</small></article>
      <article className="is-outside"><span>حركات داخلية</span><strong>{money(summary.internal)}</strong><small>{summary.internalCount} حركة، خارج الإجمالي</small></article>
      <article className="is-outside"><span>ملغاة</span><strong>{money(summary.cancelled)}</strong><small>{summary.cancelledCount} دفعة، خارج الإجمالي</small></article>
    </div>
  );
}

const EMPTY = "لا توجد دفعات بهذه الشروط.";

type RowsProps = { items: RegisterItem[]; onShow: (item: RegisterItem) => void };

function rowClass(item: RegisterItem) {
  return [item.cancelled ? "is-cancelled" : "", item.internal ? "is-internal" : ""].filter(Boolean).join(" ") || undefined;
}

function RegisterTable({ items, onShow }: RowsProps) {
  return (
    <div className="cash-errors-table payment-register-table">
      <table>
        <thead>
          <tr>
            <th>التاريخ</th>
            <th>النوع</th>
            <th>المدفوع له</th>
            <th>المبلغ</th>
            <th>الطريقة</th>
            <th>الحالة</th>
            <th>الفرع</th>
            <th>نفّذها</th>
            <th aria-label="إجراءات" />
          </tr>
        </thead>
        <tbody>
          {items.length === 0 ? <tr><td colSpan={9} className="cash-errors-empty">{EMPTY}</td></tr> : items.map((item) => (
            <tr key={item.id} className={rowClass(item)} onClick={() => onShow(item)}>
              <td className="payment-register-date">{formatDate(item.date)}<small className="cash-errors-sub">{formatTime(item.createdAt)}</small></td>
              <td><KindChip item={item} /></td>
              <td className="payment-register-party">
                {item.party}
                {item.kind === "Supplier" ? <small className="cash-errors-sub">{invoicesText(item)}</small> : item.reference || item.note ? <small className="cash-errors-sub">{[item.reference, item.note].filter(Boolean).join(" · ")}</small> : null}
              </td>
              <td className="cash-errors-amount">{money(item.amount)}</td>
              <td>{methodText(item.method)}{isCheque(item) ? <small className="cash-errors-sub">{chequeText(item)}</small> : null}</td>
              <td><StateChip item={item} /></td>
              <td>{item.point ?? item.branchName ?? "—"}</td>
              <td>{item.userName ?? "—"}</td>
              <td>
                <button type="button" className="cash-errors-row-action" aria-label={`عرض ${KIND_TEXT[item.kind]} ${item.party} ${money(item.amount)}`} onClick={(event) => { event.stopPropagation(); onShow(item); }}>
                  <Eye aria-hidden="true" />عرض
                </button>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

/** على الموبايل والشاشات الضيقة: بطاقة لكل دفعة، والنقر يفتح تفاصيلها. */
function RegisterCards({ items, onShow }: RowsProps) {
  return (
    <ul className="payment-register-list" aria-label="الدفعات">
      {items.length === 0 ? <li className="payment-register-empty">{EMPTY}</li> : items.map((item) => (
        <li key={item.id}>
          <button type="button" className={["payment-register-item", `is-${item.kind.toLowerCase()}`, rowClass(item) ?? ""].join(" ").trim()} onClick={() => onShow(item)}>
            <span className="payment-register-line"><b>{item.party}</b><b className="cash-errors-amount">{money(item.amount)}</b></span>
            <span className="payment-register-line"><span><KindChip item={item} /> {methodText(item.method)}</span><StateChip item={item} /></span>
            {isCheque(item) ? <span className="payment-register-cheque">{chequeText(item)}</span> : null}
            <small>{[formatDate(item.date), item.point ?? item.branchName, item.userName].filter(Boolean).join(" · ")}</small>
          </button>
        </li>
      ))}
    </ul>
  );
}

function PaymentDialog({ item, session, onOpenSupplier, onClose }: {
  item: RegisterItem;
  session: DeviceSession;
  onOpenSupplier: () => void;
  onClose: () => void;
}) {
  const images = useMemo(() => createSupplierPaymentClient(session), [session]);
  const cheque = isCheque(item);
  const rows: [string, string | null | undefined][] = [
    ["النوع", `${KIND_TEXT[item.kind]}${item.internal ? " (داخلي، خارج الإجمالي)" : ""}`],
    [item.kind === "Transfer" ? "إلى" : "المدفوع له", item.party],
    ["المبلغ", money(item.amount)],
    ["الطريقة", methodText(item.method)],
    ["رقم الشيك", item.chequeNumber],
    ["البنك", item.bankName],
    ["الاستحقاق", item.dueDate ? formatDate(item.dueDate) : null],
    ["مصدر الشيك", item.chequeSource],
    ["الحالة", STATE_TEXT[registerState(item)]],
    ["الفواتير", item.kind === "Supplier" ? invoicesText(item) : null],
    [item.kind === "Transfer" ? "استلمها" : "المستلم", item.receiverName],
    ["تاريخ الدفع", formatDate(item.date)],
    ["وقت التسجيل", `${formatDate(item.createdAt)} ${formatTime(item.createdAt)}`],
    ["الفرع", item.point ?? item.branchName],
    ["نفّذها", item.userName],
    ["المرجع", item.reference],
    ["الملاحظة", item.note],
    ["ألغاها", item.cancelledBy],
    ["سبب الإلغاء", item.cancelReason],
  ];
  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog ledger-entry-dialog" role="dialog" aria-modal="true" aria-label="تفاصيل الدفعة">
        <h3>تفاصيل الدفعة</h3>
        <dl className="ledger-entry-details">
          {rows.filter(([, value]) => value).map(([label, value]) => <div key={label}><dt>{label}</dt><dd>{value}</dd></div>)}
        </dl>
        {item.hasImage ? <PaymentImage client={images} paymentId={item.id} /> : cheque ? <p className="purchase-hint">لا توجد صورة لهذا الشيك.</p> : null}
        <div className="purchase-dialog-actions">
          {item.kind === "Supplier" ? <button type="button" onClick={onOpenSupplier}>كشف التاجر</button> : null}
          <button type="button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </div>
  );
}
