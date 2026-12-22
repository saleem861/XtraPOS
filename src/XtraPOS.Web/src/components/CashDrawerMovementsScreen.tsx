import { Ban, CheckCheck, FileSpreadsheet, RefreshCw, RotateCcw } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  createDrawerMovesClient,
  drawerMovesQuery,
  emptyDrawerMovesFilters,
  isResentMove,
  money,
  moveDoneText,
  moveKindText,
  moveStatusText,
  rejectEffectText,
  signedMoney,
  today,
  type DrawerMoveItem,
  type DrawerMoveKind,
  type DrawerMovesFilters,
  type DrawerMovesList,
  type DrawerMovesSummary,
} from "../api/cashDrawerMovements";
import { formatDateTime, periodText } from "../dateFormat";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { DateInput } from "./DateInput";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./employeeCashErrors.css";
import "./cashDrawerMovements.css";

function stamp(value: string) {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : formatDateTime(date);
}

function amountClass(item: DrawerMoveItem) {
  if (!item.counted) return "is-zero";
  return item.amount < 0 ? "is-short" : "is-over";
}

function kindClass(item: DrawerMoveItem) {
  if (item.kind === "Transfer") return item.direction === "In" ? "is-in" : "is-out";
  if (item.kind === "SupplierPayment") return "is-supplier";
  return item.kind === "Expense" ? "is-expense" : "is-budget";
}

/** أثر الحركة كما يظهر: المبلغ بإشارته، أو المبلغ بين قوسين إن كانت لا تمس الجرار. */
function shownAmount(item: DrawerMoveItem) {
  if (item.counted) return signedMoney(item.amount);
  return `(${money(Math.abs(item.amount))})`;
}

/** «منها وصولات» تحت المبلغ للعلم فقط: الجرار يُطابق بالمجموع. */
export function receiptsNote(item: Pick<DrawerMoveItem, "receipts">) {
  const receipts = Math.abs(item.receipts ?? 0);
  return receipts > 0 ? `منها وصولات ${money(receipts)}` : null;
}

function ReceiptsNote({ item }: { item: DrawerMoveItem }) {
  const note = receiptsNote(item);
  return note ? <small className="drawer-moves-receipts">{note}</small> : null;
}

const KIND_FILTER_TEXT: Record<string, string> = { Transfer: "التحويلات", Expense: "النفقات", SupplierPayment: "دفعات التجار", Budget: "الميزانيات" };

/**
 * «التدقيق والمراجعة ← حركات الجرار»: ما دخل جرار نقطة أو خرج منه غير المبيعات
 * (تحويلات صادرة وواردة، نفقات، ميزانيات). الفرع والنقطة إلزاميان، والافتراض نقطة هذا الجهاز واليوم.
 */
export function CashDrawerMovementsScreen({ session, user, onBack }: { session: DeviceSession; user: CurrentUser; onBack: () => void }) {
  const client = useMemo(() => createDrawerMovesClient(session), [session]);
  const [filters, setFilters] = useState<DrawerMovesFilters>(() => emptyDrawerMovesFilters());
  const [data, setData] = useState<DrawerMovesList | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [rejecting, setRejecting] = useState<DrawerMoveItem | null>(null);
  const request = useRef(0);
  const loadedKey = useRef<string | null>(null);

  const load = useCallback(async (next: DrawerMovesFilters) => {
    const id = request.current + 1;
    request.current = id;
    setLoading(true);
    setError("");
    try {
      const list = await client.list(next);
      if (request.current !== id) return;
      setData(list);
      if (!next.branchId || !next.stationId) {
        // الخادم اختار فرع ونقطة هذا الجهاز: تظهر في القوائم دون تحميل ثانٍ.
        const resolved = { ...next, branchId: list.branchId, stationId: list.stationId };
        loadedKey.current = drawerMovesQuery(resolved).toString();
        setFilters(resolved);
      } else {
        loadedKey.current = drawerMovesQuery(next).toString();
      }
    } catch (caught) {
      if (request.current === id) setError(caught instanceof Error ? caught.message : "تعذر تحميل حركات الجرار.");
    } finally {
      if (request.current === id) setLoading(false);
    }
  }, [client]);

  useEffect(() => {
    if (loadedKey.current === drawerMovesQuery(filters).toString()) return;
    const timer = window.setTimeout(() => void load(filters), 300);
    return () => window.clearTimeout(timer);
  }, [filters, load]);

  const branches = useMemo(() => {
    const list = data?.options.branches ?? [];
    if (data && !list.some((branch) => branch.id === data.branchId)) {
      return [{ id: data.branchId, name: data.branchName ?? user.branchName }, ...list];
    }
    return list;
  }, [data, user.branchName]);
  const stations = useMemo(() => {
    const list = (data?.options.stations ?? []).filter((station) => station.branchId === filters.branchId);
    if (data && filters.stationId === data.stationId && !list.some((station) => station.id === data.stationId)) {
      return [{ id: data.stationId, branchId: filters.branchId, stationNumber: data.stationNumber ?? 0, name: data.stationName ?? user.stationName }, ...list];
    }
    return list;
  }, [data, filters.branchId, filters.stationId, user.stationName]);
  const items = data?.items ?? [];

  function change(patch: Partial<DrawerMovesFilters>) {
    setInfo("");
    setFilters((current) => ({ ...current, ...patch }));
  }

  function chooseBranch(branchId: string) {
    const first = (data?.options.stations ?? []).find((station) => station.branchId === branchId);
    change({ branchId, stationId: first?.id ?? "" });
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

  function startReject(item: DrawerMoveItem) {
    setInfo("");
    setRejecting(item);
  }

  const filtering = filters.from !== today() || filters.to !== today() || !!filters.kind;
  const summary = [periodText(filters.from, filters.to, today()), filters.kind ? KIND_FILTER_TEXT[filters.kind] : ""].filter(Boolean).join(" · ");
  const pointLabel = data ? `${data.branchName ?? ""} · نقطة ${data.stationNumber ?? ""} ${data.stationName ?? ""}`.trim() : user.branchName;

  return (
    <section className="new-customer sales-review cash-errors drawer-moves" dir="rtl" aria-label="حركات الجرار">
      <ScreenHeader title="حركات الجرار" context={pointLabel} onBack={onBack} />
      <div className="cash-errors-body">
        <FloatingFilters
          className="cash-errors-filters"
          active={filtering}
          summary={summary}
          resetKey={JSON.stringify(filters)}
          main={<>
            <label>الفرع
              <select value={filters.branchId} disabled={!data?.canManageAll} aria-label="الفرع" onChange={(event) => chooseBranch(event.target.value)}>
                {filters.branchId ? null : <option value="">{user.branchName}</option>}
                {branches.map((branch) => <option key={branch.id} value={branch.id}>{branch.name}</option>)}
              </select>
            </label>
            <label>النقطة
              <select value={filters.stationId} aria-label="النقطة" onChange={(event) => change({ stationId: event.target.value })}>
                {filters.stationId ? null : <option value="">{filters.branchId ? "اختر النقطة" : user.stationName}</option>}
                {stations.map((station) => <option key={station.id} value={station.id}>{station.stationNumber} — {station.name}</option>)}
              </select>
            </label>
          </>}
        >
          <label className="drawer-moves-date">من<DateInput value={filters.from} onChange={(event) => change({ from: event.target.value })} /></label>
          <label className="drawer-moves-date">إلى<DateInput value={filters.to} onChange={(event) => change({ to: event.target.value })} /></label>
          <div className="cash-errors-presets floating-wide">
            <button type="button" onClick={() => shiftDays(0)}>اليوم</button>
            <button type="button" onClick={() => shiftDays(-1)}>أمس</button>
            <button type="button" onClick={() => {
              const start = new Date();
              start.setDate(1);
              change({ from: today(start), to: today() });
            }}>هذا الشهر</button>
          </div>
          <label>النوع
            <select value={filters.kind} aria-label="النوع" onChange={(event) => change({ kind: event.target.value as DrawerMoveKind })}>
              <option value="">كل الحركات</option>
              <option value="Transfer">التحويلات</option>
              <option value="Expense">النفقات</option>
              <option value="SupplierPayment">دفعات التجار</option>
              <option value="Budget">الميزانيات</option>
            </select>
          </label>
          <div className="cash-errors-tools floating-wide">
            <button type="button" onClick={() => void load(filters)}><RefreshCw aria-hidden="true" />تحديث</button>
            <button type="button" onClick={() => { loadedKey.current = null; setFilters(emptyDrawerMovesFilters()); }}><RotateCcw aria-hidden="true" />نقطتي اليوم</button>
            <button type="button" className="is-excel" onClick={() => void exportExcel()}><FileSpreadsheet aria-hidden="true" />Excel</button>
          </div>
        </FloatingFilters>

        {data?.notice ? <p className="cash-errors-notice">{data.notice}</p> : null}
        {data?.truncated ? <p className="cash-errors-notice">تظهر أحدث 2000 حركة فقط. ضيّق الفترة.</p> : null}
        {data ? <SummaryCards summary={data.summary} /> : null}

        <div className="cash-errors-results" style={{ position: "relative" }}>
          {error ? <p className="form-error" role="alert">{error}</p> : null}
          {info ? <p className="update-result is-ok" role="status">{info}</p> : null}
          {loading && !data ? <Waiting label="جاري تحميل حركات الجرار…" /> : null}
          {loading && data ? <Waiting variant="overlay" label="جاري التحديث…" /> : null}
          {data ? <MovesTable items={items} canReject={data.canReject} onReject={startReject} /> : null}
          {data ? <MovesCards items={items} canReject={data.canReject} onReject={startReject} /> : null}
        </div>
      </div>

      {rejecting ? (
        <RejectDialog
          item={rejecting}
          onCancel={() => setRejecting(null)}
          onSubmit={async (reason) => {
            const result = await client.reject(rejecting, reason);
            setRejecting(null);
            setInfo(result.message);
            await load(filters);
          }}
        />
      ) : null}
    </section>
  );
}

function SummaryCards({ summary }: { summary: DrawerMovesSummary }) {
  return (
    <div className="cash-errors-cards drawer-moves-cards-summary">
      <article className="is-over"><span>دخل الجرار</span><strong>{money(summary.totalIn)}</strong><small>تحويلات واردة {money(summary.transfersIn)}</small></article>
      <article className="is-short"><span>خرج من الجرار</span><strong>{money(summary.totalOut)}</strong><small>{summary.count} حركة</small></article>
      <article><span>تحويلات صادرة</span><strong>{money(summary.transfersOut)}</strong>{summary.pending ? <small>{summary.pending} بانتظار الاستقبال</small> : null}</article>
      <article><span>النفقات</span><strong>{money(summary.expenses)}</strong></article>
      <article><span>دفعات التجار</span><strong>{money(summary.supplierPayments ?? 0)}</strong></article>
      <article><span>الميزانيات</span><strong>{money(summary.budgets)}</strong></article>
      <article className="is-net"><span>الصافي على الجرار</span><strong>{signedMoney(summary.net)}</strong>{summary.receiptsNet ? <small>منه وصولات {money(Math.abs(summary.receiptsNet))}</small> : null}</article>
    </div>
  );
}

type RowActions = { canReject: boolean; onReject: (item: DrawerMoveItem) => void };

function RejectButton({ item, canReject, onReject }: { item: DrawerMoveItem } & RowActions) {
  if (!canReject) return null;
  if (!item.rejectable) {
    const done = moveDoneText(item);
    return done ? <span className="drawer-moves-done">{done}</span> : null;
  }
  return (
    <>
    {isResentMove(item) ? <span className="drawer-moves-resent">تحويل جديد أُعيد إرساله بعد رفض سابق</span> : null}
    <button type="button" className="cash-errors-row-action drawer-moves-reject" aria-label={`رفض ${moveKindText(item)} ${money(Math.abs(item.amount))}`} onClick={() => onReject(item)}>
      <Ban aria-hidden="true" />رفض الحركة
    </button>
    </>
  );
}

export function MovesTable({ items, canReject, onReject }: { items: DrawerMoveItem[] } & RowActions) {
  return (
    <div className="cash-errors-table drawer-moves-table">
      <table>
        <thead>
          <tr>
            <th>التاريخ</th>
            <th>النوع</th>
            <th>من / إلى / الوجهة</th>
            <th>المبلغ</th>
            <th>الحالة</th>
            <th>الملاحظة</th>
            <th>الموظف</th>
            <th>المرجع</th>
            {canReject ? <th>إجراءات</th> : null}
          </tr>
        </thead>
        <tbody>
          {items.length === 0 ? <tr><td colSpan={canReject ? 9 : 8} className="cash-errors-empty">لا توجد حركات على هذه النقطة في الفترة المختارة.</td></tr> : items.map((item) => (
            <tr key={item.moveId} className={item.counted ? undefined : "is-closed"}>
              <td>{stamp(item.at)}</td>
              <td><span className={`drawer-moves-kind ${kindClass(item)}`}>{moveKindText(item)}</span></td>
              <td>{item.counterpart}</td>
              <td className={`cash-errors-amount ${amountClass(item)}`}>{shownAmount(item)}<ReceiptsNote item={item} /></td>
              <td>{moveStatusText(item)}</td>
              <td className="cash-errors-reason">{item.note || "—"}</td>
              <td>{item.userName || "—"}</td>
              <td>{item.reference ?? "—"}</td>
              {canReject ? <td className="drawer-moves-actions">{item.rejectable || moveDoneText(item) ? <RejectButton item={item} canReject={canReject} onReject={onReject} /> : "—"}</td> : null}
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}

/** على الموبايل والشاشات الضيقة: بطاقة لكل حركة بدل الجدول. */
export function MovesCards({ items, canReject, onReject }: { items: DrawerMoveItem[] } & RowActions) {
  return (
    <ul className="drawer-moves-list" aria-label="الحركات">
      {items.length === 0 ? <li className="drawer-moves-empty">لا توجد حركات على هذه النقطة في الفترة المختارة.</li> : items.map((item) => (
        <li key={item.moveId} className={`drawer-moves-item ${kindClass(item)}${item.counted ? "" : " is-closed"}`}>
          <div className="drawer-moves-item-top">
            <span className={`drawer-moves-kind ${kindClass(item)}`}>{moveKindText(item)}</span>
            <b className={`cash-errors-amount ${amountClass(item)}`}>{shownAmount(item)}<ReceiptsNote item={item} /></b>
          </div>
          <p className="drawer-moves-item-what">{item.counterpart}</p>
          {item.note ? <p className="drawer-moves-item-note">{item.note}</p> : null}
          <small>{stamp(item.at)} · {item.userName || "—"} · {moveStatusText(item)}</small>
          <RejectButton item={item} canReject={canReject} onReject={onReject} />
        </li>
      ))}
    </ul>
  );
}

function RejectDialog({ item, onCancel, onSubmit }: {
  item: DrawerMoveItem;
  onCancel: () => void;
  onSubmit: (reason: string) => Promise<void>;
}) {
  const [reason, setReason] = useState("");
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");

  async function submit() {
    if (!reason.trim()) {
      setError("اكتب سبب الرفض.");
      return;
    }
    setPending(true);
    setError("");
    try {
      await onSubmit(reason);
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر رفض الحركة.");
      setPending(false);
    }
  }

  return (
    <div className="cash-errors-dialog-backdrop" role="presentation">
      <div className="cash-errors-dialog" role="dialog" aria-modal="true" aria-label="رفض الحركة" style={{ position: "relative" }}>
        <h3>رفض الحركة</h3>
        <p className="cash-errors-dialog-who">{moveKindText(item)} — {money(Math.abs(item.amount))} — {item.counterpart}</p>
        <p className="cash-errors-dialog-explain">{rejectEffectText(item)}</p>
        <label className="cash-errors-field">سبب الرفض
          <textarea rows={3} value={reason} maxLength={250} onChange={(event) => setReason(event.target.value)} />
        </label>
        {error ? <p className="form-error">{error}</p> : null}
        <div className="cash-errors-dialog-actions">
          <button type="button" className="primary-button" disabled={pending} onClick={() => void submit()}><CheckCheck aria-hidden="true" />تأكيد الرفض</button>
          <button type="button" className="ghost-button" disabled={pending} onClick={onCancel}>رجوع</button>
        </div>
        {pending ? <Waiting variant="overlay" label="جاري الرفض…" /> : null}
      </div>
    </div>
  );
}
