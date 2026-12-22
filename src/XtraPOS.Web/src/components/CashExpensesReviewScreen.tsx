import { CheckCheck, FileSpreadsheet, RefreshCw, RotateCcw, Trash2 } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  canReverseItem,
  createExpenseReviewClient,
  emptyExpenseFilters,
  expenseStateText,
  money,
  today,
  type ExpenseReviewFilters,
  type ExpenseReviewItem,
  type ExpenseReviewList,
  type ExpenseReviewStatus,
  type ExpenseReviewSummary,
} from "../api/cashExpenseReview";
import { usesDesktopCustomerKeyboard } from "../customers/newCustomerForm";
import { distinctBy } from "../distinct";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { formatDateTime, periodText } from "../dateFormat";
import { DateInput } from "./DateInput";
import { FullKeyboard } from "./FullKeyboard";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./employeeCashErrors.css";

function stamp(value: string) {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : formatDateTime(date);
}

function stateClass(item: ExpenseReviewItem) {
  if (item.reversalOf) return "is-offset";
  if (item.reversedBy) return "is-waived";
  return "is-settled";
}

const EXPENSE_STATUS_TEXT: Record<string, string> = { Active: "فعّالة", Reversed: "معكوسة", Reversal: "قيود العكس" };

/** «التدقيق والمراجعة ← النفقات»: استعراض نفقات الجرار وعكسها. لا يوجد حذف. */
export function CashExpensesReviewScreen({ session, user, onBack }: { session: DeviceSession; user: CurrentUser; onBack: () => void }) {
  const client = useMemo(() => createExpenseReviewClient(session), [session]);
  const desktop = usesDesktopCustomerKeyboard();
  const [keyboardOpen] = useFullKeyboardVisible();
  const [filters, setFilters] = useState<ExpenseReviewFilters>(() => emptyExpenseFilters());
  const [data, setData] = useState<ExpenseReviewList | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [reversing, setReversing] = useState<ExpenseReviewItem | null>(null);
  const request = useRef(0);

  const load = useCallback(async (next: ExpenseReviewFilters) => {
    const id = request.current + 1;
    request.current = id;
    setLoading(true);
    setError("");
    try {
      const list = await client.list(next);
      if (request.current === id) setData(list);
    } catch (caught) {
      if (request.current === id) setError(caught instanceof Error ? caught.message : "تعذر تحميل النفقات.");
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
  const users = useMemo(() => distinctBy(lists?.users, (row) => row.name), [lists]);
  const destinations = useMemo(() => distinctBy(data?.options.destinations, (row) => row.name), [data]);
  const items = data?.items ?? [];

  const empty = emptyExpenseFilters();
  const filtering = (Object.keys(empty) as (keyof ExpenseReviewFilters)[]).some((key) => filters[key] !== empty[key]);
  const summary = [
    periodText(filters.from, filters.to, today()),
    filters.destinationId ? destinations.find((row) => row.id === filters.destinationId)?.name ?? "" : "",
    filters.userId ? users.find((row) => row.id === filters.userId)?.name ?? "" : "",
    filters.status ? EXPENSE_STATUS_TEXT[filters.status] : "",
    filters.search.trim() ? `«${filters.search.trim()}»` : "",
  ].filter(Boolean).join(" · ");

  function change(patch: Partial<ExpenseReviewFilters>) {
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
    <section className={desktop && keyboardOpen ? "new-customer sales-review has-keyboard cash-errors" : "new-customer sales-review cash-errors"} dir="rtl" aria-label="النفقات">
      <ScreenHeader title="النفقات" context={user.branchName} onBack={onBack} />
      <div className="cash-errors-body">
        <FloatingFilters
          className="cash-errors-filters"
          active={filtering}
          summary={summary}
          resetKey={JSON.stringify(filters)}
          lead={<>
            <label>من<DateInput value={filters.from} onChange={(event) => change({ from: event.target.value })} /></label>
            <label>إلى<DateInput value={filters.to} onChange={(event) => change({ to: event.target.value })} /></label>
            <div className="cash-errors-presets floating-wide">
              <button type="button" onClick={() => shiftDays(0)}>اليوم</button>
              <button type="button" onClick={() => shiftDays(-1)}>أمس</button>
              <button type="button" onClick={() => {
                const start = new Date();
                start.setDate(1);
                change({ from: today(start), to: today() });
              }}>هذا الشهر</button>
            </div>
          </>}
          main={<>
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
          </>}
        >
          <label>وجهة الإنفاق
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
            <select value={filters.status} onChange={(event) => change({ status: event.target.value as ExpenseReviewStatus })}>
              <option value="">الكل</option>
              <option value="Active">فعّالة</option>
              <option value="Reversed">معكوسة</option>
              <option value="Reversal">قيود العكس</option>
            </select>
          </label>
          <label>بحث
            <input value={filters.search} placeholder="ملاحظة أو وجهة" onChange={(event) => change({ search: event.target.value })} style={{ minWidth: 140, width: 160 }} />
          </label>
          <div className="cash-errors-tools floating-wide">
            <button type="button" onClick={() => void load(filters)}><RefreshCw aria-hidden="true" />تحديث</button>
            <button type="button" className="is-danger" onClick={() => setFilters(emptyExpenseFilters())}><Trash2 aria-hidden="true" />إلغاء الفلاتر</button>
            <button type="button" className="is-excel" onClick={() => void exportExcel()}><FileSpreadsheet aria-hidden="true" />Excel</button>
          </div>
        </FloatingFilters>

        {data?.notice ? <p className="cash-errors-notice">{data.notice}</p> : null}
        {data?.truncated ? <p className="cash-errors-notice">تظهر أحدث 2000 نفقة فقط. ضيّق الفترة أو الفلاتر.</p> : null}
        {data ? <SummaryCards summary={data.summary} /> : null}

        <div className="cash-errors-results" style={{ position: "relative" }}>
          {error ? <p className="form-error" role="alert">{error}</p> : null}
          {info ? <p className="update-result is-ok" role="status">{info}</p> : null}
          {loading && !data ? <Waiting label="جاري تحميل النفقات…" /> : null}
          {loading && data ? <Waiting variant="overlay" label="جاري التحديث…" /> : null}
          {data ? <ExpensesTable items={items} canReverse={data.canReverse} onReverse={(item) => { setInfo(""); setReversing(item); }} /> : null}
        </div>
      </div>

      {reversing ? (
        <ReverseDialog
          item={reversing}
          onCancel={() => setReversing(null)}
          onSubmit={async (reason) => {
            const result = await client.reverse(reversing.expenseId, reason);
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

function SummaryCards({ summary }: { summary: ExpenseReviewSummary }) {
  return (
    <div className="cash-errors-cards">
      <article><span>عدد النفقات</span><strong>{summary.count}</strong></article>
      <article className="is-short"><span>مجموع النفقات</span><strong>{money(summary.total)}</strong></article>
      <article><span>المعكوس</span><strong>{money(summary.reversed)}</strong><small>{summary.reversedCount} نفقة</small></article>
      <article className="is-net"><span>الصافي</span><strong>{money(summary.net)}</strong></article>
    </div>
  );
}

export function ExpensesTable({ items, canReverse, onReverse }: {
  items: ExpenseReviewItem[];
  canReverse: boolean;
  onReverse: (item: ExpenseReviewItem) => void;
}) {
  return (
    <div className="cash-errors-table">
      <table>
        <thead>
          <tr>
            <th>التاريخ</th>
            <th>الفرع</th>
            <th>النقطة</th>
            <th>وجهة الإنفاق</th>
            <th>المبلغ</th>
            <th>الملاحظة</th>
            <th>الموظف</th>
            <th>الحالة</th>
            <th>إجراءات</th>
          </tr>
        </thead>
        <tbody>
          {items.length === 0 ? <tr><td colSpan={9} className="cash-errors-empty">لا توجد نفقات مطابقة.</td></tr> : items.map((item) => (
            <tr key={item.expenseId} className={canReverseItem(item) ? undefined : "is-closed"}>
              <td>{stamp(item.spentAt)}</td>
              <td>{item.branchName ?? "—"}</td>
              <td>{item.stationNumber != null ? `${item.stationNumber} ${item.stationName ?? ""}` : "—"}</td>
              <td>{item.destination}</td>
              <td className={`cash-errors-amount ${item.amount < 0 ? "is-over" : "is-short"}`}>{money(item.amount)}</td>
              <td className="cash-errors-reason">{item.note || "—"}</td>
              <td>{item.userName}</td>
              <td>
                <span className={`cash-errors-status ${stateClass(item)}`}>{expenseStateText(item)}</span>
                {item.reversedByName ? <small className="cash-errors-sub">عكسها {item.reversedByName}{item.reversedAt ? ` — ${stamp(item.reversedAt)}` : ""}</small> : null}
              </td>
              <td>
                {canReverse && canReverseItem(item) ? (
                  <button type="button" className="cash-errors-row-action" aria-label={`عكس نفقة ${item.destination} ${money(item.amount)}`} onClick={() => onReverse(item)}>
                    <RotateCcw aria-hidden="true" />عكس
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
  item: ExpenseReviewItem;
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
      setError(caught instanceof Error ? caught.message : "تعذر عكس النفقة.");
      setPending(false);
    }
  }

  return (
    <div className="cash-errors-dialog-backdrop" role="presentation">
      <div className="cash-errors-dialog" role="dialog" aria-modal="true" aria-label="عكس النفقة" style={{ position: "relative" }}>
        <h3>عكس النفقة</h3>
        <p className="cash-errors-dialog-who">{item.destination} — {money(item.amount)} — {item.branchName ?? ""} {item.stationNumber != null ? `نقطة ${item.stationNumber}` : ""}</p>
        <p className="cash-errors-dialog-explain">
          تُسجَّل نفقة إضافية بقيمة <strong className="is-over">{money(-item.amount)}</strong> على نفس الفرع والنقطة، فيعود المبلغ إلى الجرار ويصير صافي النفقة صفراً.
        </p>
        <label className="cash-errors-field">سبب العكس (اختياري)
          <textarea rows={3} value={reason} maxLength={250} onChange={(event) => setReason(event.target.value)} />
        </label>
        <p className="cash-errors-dialog-hint">النفقة الأصلية تبقى كما هي ولا تُحذف، ويظهر قيد العكس تحتها في الاستعراض.</p>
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
