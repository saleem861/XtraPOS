import { CheckCheck, FileSpreadsheet, RefreshCw, RotateCcw, SlidersHorizontal, Trash2 } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  canReverseItem,
  createBudgetReviewClient,
  emptyBudgetFilters,
  budgetStateText,
  money,
  today,
  type BudgetReviewFilters,
  type BudgetReviewItem,
  type BudgetReviewList,
  type BudgetReviewStatus,
  type BudgetReviewSummary,
} from "../api/cashBudgetReview";
import { usesDesktopCustomerKeyboard } from "../customers/newCustomerForm";
import { distinctBy } from "../distinct";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { formatDateTime } from "../dateFormat";
import { DateInput } from "./DateInput";
import { FullKeyboard } from "./FullKeyboard";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./employeeCashErrors.css";

function stamp(value: string) {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : formatDateTime(date);
}

/** «2026-12-17» ← «17/12» لسطر ملخّص الفلاتر على الموبايل. */
function shortDay(value: string) {
  const [, month, day] = value.split("-");
  return day && month ? `${day}/${month}` : "…";
}

const STATUS_TEXT: Record<string, string> = { Active: "فعّالة", Reversed: "معكوسة", Reversal: "قيود العكس" };

function stateClass(item: BudgetReviewItem) {
  if (item.reversalOf) return "is-offset";
  if (item.reversedBy) return "is-waived";
  return "is-settled";
}

/** «التدقيق والمراجعة ← الميزانيات»: استعراض ميزانيات الجرار وعكسها. لا يوجد حذف. */
export function CashBudgetsReviewScreen({ session, user, onBack }: { session: DeviceSession; user: CurrentUser; onBack: () => void }) {
  const client = useMemo(() => createBudgetReviewClient(session), [session]);
  const desktop = usesDesktopCustomerKeyboard();
  const [keyboardOpen] = useFullKeyboardVisible();
  // افتراضياً: الميزانيات الخارجة من فرع هذا الجهاز (طلب المالك 17 ديسمبر 2026).
  const defaults = useCallback((): BudgetReviewFilters => ({ ...emptyBudgetFilters(), branchId: session.branchId ?? "" }), [session.branchId]);
  const [filters, setFilters] = useState<BudgetReviewFilters>(defaults);
  // على الموبايل تُطوى الفلاتر خلف زر «فلاتر» ليظهر الجدول.
  const [filtersOpen, setFiltersOpen] = useState(false);
  const [data, setData] = useState<BudgetReviewList | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [reversing, setReversing] = useState<BudgetReviewItem | null>(null);
  const request = useRef(0);

  const load = useCallback(async (next: BudgetReviewFilters) => {
    const id = request.current + 1;
    request.current = id;
    setLoading(true);
    setError("");
    try {
      const list = await client.list(next);
      if (request.current === id) setData(list);
    } catch (caught) {
      if (request.current === id) setError(caught instanceof Error ? caught.message : "تعذر تحميل الميزانيات.");
    } finally {
      if (request.current === id) setLoading(false);
    }
  }, [client]);

  // التصفية تُطبَّق تلقائياً بعد لحظة من آخر تغيير.
  useEffect(() => {
    const timer = window.setTimeout(() => void load(filters), 300);
    return () => window.clearTimeout(timer);
  }, [filters, load]);

  const lists = data?.options.lists;
  const branches = useMemo(() => {
    const list = distinctBy(lists?.branches, (branch) => branch.name);
    if (!data || data.canManageAll) return list;
    return list.filter((branch) => branch.id === data.scopedBranchId || (!!data.scopedBranchName && branch.name === data.scopedBranchName));
  }, [lists, data]);
  const stations = useMemo(() => {
    const allowed = new Set((filters.branchId ? branches.filter((branch) => branch.id === filters.branchId) : data?.canManageAll ? [] : branches).map((branch) => branch.id));
    return distinctBy(
      (lists?.stations ?? []).filter((station) => allowed.size === 0 ? !filters.branchId : allowed.has(station.branchId)),
      (station) => `${station.stationNumber}|${station.name}`,
    );
  }, [lists, filters.branchId, branches, data]);
  // إن لم يطابق معرّف فرع الجهاز قائمة الفروع، يُطابَق بالاسم مرة واحدة.
  const branchMatched = useRef(false);
  useEffect(() => {
    if (branchMatched.current || !data?.canManageAll || branches.length === 0) return;
    branchMatched.current = true;
    if (!filters.branchId || branches.some((branch) => branch.id === filters.branchId)) return;
    const byName = branches.find((branch) => branch.name === session.branchName);
    setFilters((current) => ({ ...current, branchId: byName?.id ?? "" }));
  }, [data, branches, filters.branchId, session.branchName]);
  const users = useMemo(() => distinctBy(lists?.users, (row) => row.name), [lists]);
  const destinations = useMemo(() => distinctBy(data?.options.destinations, (row) => row.name), [data]);
  const items = data?.items ?? [];

  const isToday = filters.from === today() && filters.to === today();
  const filtering = !isToday || (!!data?.canManageAll && filters.branchId !== session.branchId)
    || !!filters.stationId || !!filters.destinationId || !!filters.userId || !!filters.status || !!filters.search.trim();
  const branchText = !data?.canManageAll && data
    ? data.scopedBranchName ?? session.branchName ?? "فرعي"
    : filters.branchId ? branches.find((branch) => branch.id === filters.branchId)?.name ?? session.branchName ?? "" : "كل الفروع";
  const summary = [
    isToday ? "اليوم" : `${shortDay(filters.from)} – ${shortDay(filters.to)}`,
    branchText,
    filters.stationId ? `نقطة ${stations.find((station) => station.id === filters.stationId)?.stationNumber ?? ""}` : "",
    filters.destinationId ? destinations.find((row) => row.id === filters.destinationId)?.name ?? "" : "",
    filters.userId ? users.find((row) => row.id === filters.userId)?.name ?? "" : "",
    filters.status ? STATUS_TEXT[filters.status] ?? "" : "",
    filters.search.trim() ? `«${filters.search.trim()}»` : "",
  ].filter(Boolean).join(" · ");

  function change(patch: Partial<BudgetReviewFilters>) {
    setInfo("");
    setFilters((current) => ({ ...current, ...patch }));
  }

  function shiftDays(days: number) {
    const date = new Date();
    date.setDate(date.getDate() + days);
    change({ from: today(date), to: today(date) });
  }

  async function exportExcel() {
    try {
      const file = await client.exportExcel(filters);
      const link = document.createElement("a");
      link.href = URL.createObjectURL(file.blob);
      link.download = file.fileName;
      link.click();
      URL.revokeObjectURL(link.href);
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر التصدير.");
    }
  }

  return (
    <section className={desktop && keyboardOpen ? "new-customer sales-review has-keyboard cash-errors" : "new-customer sales-review cash-errors"} dir="rtl" aria-label="الميزانيات">
      <ScreenHeader title="الميزانيات" context={user.branchName} onBack={onBack} />
      <div className="cash-errors-body">
        <div className={filtersOpen ? "cash-errors-filters cash-filters-fold is-open" : "cash-errors-filters cash-filters-fold"}>
          <div className="cash-filters-head">
            <span className="cash-filters-summary">{summary}</span>
            <button type="button" className={filtering ? "ledger-filters-toggle is-active" : "ledger-filters-toggle"} aria-expanded={filtersOpen} onClick={() => setFiltersOpen((open) => !open)}>
              <SlidersHorizontal aria-hidden="true" />فلاتر{filtering ? <span className="ledger-filters-dot" aria-label="فلاتر مفعّلة" /> : null}
            </button>
          </div>
          <label className="cash-filters-date">من تاريخ<DateInput value={filters.from} onChange={(event) => change({ from: event.target.value })} /></label>
          <label className="cash-filters-date">إلى تاريخ<DateInput value={filters.to} onChange={(event) => change({ to: event.target.value })} /></label>
          <div className="cash-errors-presets">
            <button type="button" onClick={() => shiftDays(0)}>اليوم</button>
            <button type="button" onClick={() => shiftDays(-1)}>أمس</button>
            <button type="button" onClick={() => {
              const start = new Date();
              start.setDate(1);
              change({ from: today(start), to: today() });
            }}>هذا الشهر</button>
          </div>
          <label>الفرع
            <select value={filters.branchId} disabled={!data?.canManageAll} onChange={(event) => change({ branchId: event.target.value, stationId: "" })}>
              <option value="">{data?.canManageAll ? "كل الفروع" : "فرعي"}</option>
              {branches.map((branch) => <option key={branch.id} value={branch.id}>{branch.name}</option>)}
            </select>
          </label>
          <label>النقطة
            <select value={filters.stationId} onChange={(event) => change({ stationId: event.target.value })}>
              <option value="">كل النقاط</option>
              {stations.map((station) => <option key={station.id} value={station.id}>{station.stationNumber} — {station.name}</option>)}
            </select>
          </label>
          <label>وجهة الميزانية
            <select value={filters.destinationId} onChange={(event) => change({ destinationId: event.target.value })}>
              <option value="">كل الوجهات</option>
              {destinations.map((row) => <option key={row.id} value={row.id}>{row.name}</option>)}
            </select>
          </label>
          <label>الموظف
            <select value={filters.userId} onChange={(event) => change({ userId: event.target.value })}>
              <option value="">كل الموظفين</option>
              {users.map((row) => <option key={row.id} value={row.id}>{row.name}</option>)}
            </select>
          </label>
          <label>الحالة
            <select value={filters.status} onChange={(event) => change({ status: event.target.value as BudgetReviewStatus })}>
              <option value="">الكل</option>
              <option value="Active">فعّالة</option>
              <option value="Reversed">معكوسة</option>
              <option value="Reversal">قيود العكس</option>
            </select>
          </label>
          <label>بحث
            <input value={filters.search} placeholder="ملاحظة أو وجهة" onChange={(event) => change({ search: event.target.value })} style={{ minWidth: 140, width: 160 }} />
          </label>
          <div className="cash-errors-tools">
            <button type="button" onClick={() => void load(filters)}><RefreshCw aria-hidden="true" />تحديث</button>
            <button type="button" className="is-danger" onClick={() => { setInfo(""); setFilters(defaults()); }}><Trash2 aria-hidden="true" />إلغاء الفلاتر</button>
            <button type="button" className="is-excel" onClick={() => void exportExcel()}><FileSpreadsheet aria-hidden="true" />Excel</button>
          </div>
        </div>

        {data?.notice ? <p className="cash-errors-notice">{data.notice}</p> : null}
        {data?.truncated ? <p className="cash-errors-notice">تظهر أحدث 2000 ميزانية فقط. ضيّق الفترة أو الفلاتر.</p> : null}
        {data ? <SummaryCards summary={data.summary} /> : null}

        <div className="cash-errors-results" style={{ position: "relative" }}>
          {error ? <p className="form-error" role="alert">{error}</p> : null}
          {info ? <p className="update-result is-ok" role="status">{info}</p> : null}
          {loading && !data ? <Waiting label="جاري تحميل الميزانيات…" /> : null}
          {loading && data ? <Waiting variant="overlay" label="جاري التحديث…" /> : null}
          {data ? <BudgetsTable items={items} canReverse={data.canReverse} onReverse={(item) => { setInfo(""); setReversing(item); }} /> : null}
        </div>
      </div>

      {reversing ? (
        <ReverseDialog
          item={reversing}
          onCancel={() => setReversing(null)}
          onSubmit={async (reason) => {
            const result = await client.reverse(reversing.budgetId, reason);
            setReversing(null);
            setInfo(result.message);
            await load(filters);
          }}
        />
      ) : null}

      {desktop ? <KeyboardToggle /> : null}
      {desktop && keyboardOpen ? <FullKeyboard onEnter={() => void load(filters)} /> : null}
    </section>
  );
}

function SummaryCards({ summary }: { summary: BudgetReviewSummary }) {
  return (
    <div className="cash-errors-cards">
      <article><span>عدد الميزانيات</span><strong>{summary.count}</strong></article>
      <article className="is-short"><span>مجموع الميزانيات</span><strong>{money(summary.total)}</strong></article>
      <article><span>المعكوس</span><strong>{money(summary.reversed)}</strong><small>{summary.reversedCount} ميزانية</small></article>
      <article className="is-net"><span>الصافي</span><strong>{money(summary.net)}</strong></article>
    </div>
  );
}

export function BudgetsTable({ items, canReverse, onReverse }: {
  items: BudgetReviewItem[];
  canReverse: boolean;
  onReverse: (item: BudgetReviewItem) => void;
}) {
  return (
    <div className="cash-errors-table">
      <table>
        <thead>
          <tr>
            <th>التاريخ</th>
            <th>الفرع</th>
            <th>النقطة</th>
            <th>وجهة الميزانية</th>
            <th>المبلغ</th>
            <th>الملاحظة</th>
            <th>الموظف</th>
            <th>الحالة</th>
            <th>إجراءات</th>
          </tr>
        </thead>
        <tbody>
          {items.length === 0 ? <tr><td colSpan={9} className="cash-errors-empty">لا توجد ميزانيات مطابقة.</td></tr> : items.map((item) => (
            <tr key={item.budgetId} className={canReverseItem(item) ? undefined : "is-closed"}>
              <td>{stamp(item.paidAt)}</td>
              <td>{item.branchName ?? "—"}</td>
              <td>{item.stationNumber != null ? `${item.stationNumber} ${item.stationName ?? ""}` : "—"}</td>
              <td>{item.destination}</td>
              <td className={`cash-errors-amount ${item.amount < 0 ? "is-over" : "is-short"}`}>{money(item.amount)}</td>
              <td className="cash-errors-reason">{item.note || "—"}</td>
              <td>{item.userName}</td>
              <td>
                <span className={`cash-errors-status ${stateClass(item)}`}>{budgetStateText(item)}</span>
                {item.reversedByName ? <small className="cash-errors-sub">عكسها {item.reversedByName}{item.reversedAt ? ` — ${stamp(item.reversedAt)}` : ""}</small> : null}
              </td>
              <td>
                {canReverse && canReverseItem(item) ? (
                  <button type="button" className="cash-errors-row-action" aria-label={`عكس ميزانية ${item.destination} ${money(item.amount)}`} onClick={() => onReverse(item)}>
                    <RotateCcw aria-hidden="true" />عكس الحركة
                  </button>
                ) : "—"}
              </td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

function ReverseDialog({ item, onCancel, onSubmit }: {
  item: BudgetReviewItem;
  onCancel: () => void;
  onSubmit: (reason: string) => Promise<void>;
}) {
  const [reason, setReason] = useState("");
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");

  async function submit() {
    setPending(true);
    setError("");
    try {
      await onSubmit(reason);
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر عكس الميزانية.");
      setPending(false);
    }
  }

  return (
    <div className="cash-errors-dialog-backdrop" role="presentation">
      <div className="cash-errors-dialog" role="dialog" aria-modal="true" aria-label="عكس الميزانية" style={{ position: "relative" }}>
        <h3>عكس حركة الميزانية</h3>
        <p className="cash-errors-dialog-who">{item.destination} — {money(item.amount)} — {item.branchName ?? ""} {item.stationNumber != null ? `نقطة ${item.stationNumber}` : ""}</p>
        <p className="cash-errors-dialog-explain">
          يُسجَّل قيد ميزانية إضافي بقيمة <strong className="is-over">{money(-item.amount)}</strong> على نفس الفرع والنقطة، فيعود المبلغ إلى الجرار ويصير صافي الميزانية صفراً.
        </p>
        <label className="cash-errors-field">سبب العكس (اختياري)
          <textarea rows={3} value={reason} maxLength={250} onChange={(event) => setReason(event.target.value)} />
        </label>
        <p className="cash-errors-dialog-hint">الميزانية الأصلية تبقى كما هي ولا تُحذف، ويظهر قيد العكس تحتها في الاستعراض.</p>
        {error ? <p className="form-error">{error}</p> : null}
        <div className="cash-errors-dialog-actions">
          <button type="button" className="primary-button" disabled={pending} onClick={() => void submit()}><CheckCheck aria-hidden="true" />تأكيد العكس</button>
          <button type="button" className="ghost-button" disabled={pending} onClick={onCancel}>رجوع</button>
        </div>
        {pending ? <Waiting variant="overlay" label="جاري العكس…" /> : null}
      </div>
    </div>
  );
}
