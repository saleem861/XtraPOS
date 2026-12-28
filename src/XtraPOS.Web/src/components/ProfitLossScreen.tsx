import { useEffect, useRef, useState } from "react";
import { deviceHeaders } from "../api/client";
import type { DeviceSession } from "../types/setup";
import { DateInput } from "./DateInput";
import { periodText } from "../dateFormat";
import { isPhoneUi } from "../centralHost/mobile";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { payText } from "./StaffPayDialog";
import { WaitingText } from "./Waiting";

export interface ProfitLossExpense {
  name: string;
  kind: string;
  amount: number;
  perDay: number;
  basis: string;
}

export interface ProfitLossBranchRow {
  branchId: string;
  branchName: string;
  sales: number;
  grossProfit: number;
  expenses: number;
  net: number;
}

export interface ProfitLossWage {
  employeeName: string;
  type: string;
  rate: number;
  days: number;
  hours: number | null;
  amount: number;
}

export interface ProfitLossReport {
  from: string;
  to: string;
  days: number;
  branchLabel: string;
  saleCount: number;
  sales: number;
  costOfGoods: number;
  grossProfit: number;
  grossMarginPercent: number | null;
  uncostedSales: number;
  variableExpenses: number;
  fixedExpenses: number;
  totalExpenses: number;
  netProfit: number;
  result: string;
  salesPerDay: number;
  expensesPerDay: number;
  netPerDay: number;
  breakEvenSalesPerDay: number | null;
  expenses: ProfitLossExpense[];
  branchRows: ProfitLossBranchRow[];
  reasons: string[];
  recommendation: string;
  actions: string[];
  variableBasis: string | null;
  notes: string[];
  /** تكلفة كل موظف من الدوام. للمدير وحده. */
  wages?: ProfitLossWage[] | null;
}

interface BranchOption {
  branchId: string;
  branchName: string;
}

function today() {
  return new Date().toLocaleDateString("en-CA", { timeZone: "Asia/Hebron" });
}

export function money(value: number | null | undefined) {
  if (value == null || Number.isNaN(value)) return "—";
  return Math.round(value).toLocaleString("en-US");
}

/** صنف لون النتيجة. */
export function resultTone(result: string) {
  if (result === "ربح") return "is-profit";
  if (result === "خسارة") return "is-loss";
  return "is-even";
}

/**
 * «تقرير الربح والخسارة» (التدقيق والمراجعة): فترة وفرع (الافتراضي «الكل»)، ثم النتيجة وسببها وتوصية واضحة.
 * المبيعات والربح من المركز؛ المصاريف الثابتة من «التكاليف الثابتة»، والمتغيرة متوسط المدفوع فعلياً في آخر أسبوع،
 * والرواتب من الدوام و«طبيعة العمل» لكل موظف.
 */
export function ProfitLossScreen({ session, onBack, onFixedCosts }: { session: DeviceSession; onBack: () => void; onFixedCosts?: () => void }) {
  // الافتراضي: من اليوم إلى اليوم (التوقيت المحلي).
  const [dateFrom, setDateFrom] = useState(today);
  const [dateTo, setDateTo] = useState(today);
  const [branchId, setBranchId] = useState("");
  const [branches, setBranches] = useState<BranchOption[]>([]);
  const [report, setReport] = useState<ProfitLossReport | null>(null);
  const [message, setMessage] = useState("");
  const [pending, setPending] = useState(false);
  const requestId = useRef(0);

  async function load() {
    if (dateFrom > dateTo) {
      setMessage("تاريخ البداية أكبر من تاريخ النهاية.");
      return;
    }
    const id = ++requestId.current;
    setPending(true);
    setMessage("");
    try {
      const params = new URLSearchParams({ dateFrom, dateTo });
      if (branchId) params.set("branchId", branchId);
      const response = await fetch(`/api/finance/profit-loss?${params}`, { headers: deviceHeaders(session) });
      const payload = await response.json().catch(() => ({})) as { report?: ProfitLossReport; branches?: BranchOption[]; message?: string };
      if (id !== requestId.current) return;
      if (!response.ok || !payload.report) {
        setReport(null);
        setMessage(payload.message || "تعذر تحميل التقرير.");
        return;
      }
      setReport(payload.report);
      if (Array.isArray(payload.branches)) setBranches(payload.branches);
    } catch {
      if (id === requestId.current) setMessage("انقطع الاتصال. حاول مرة أخرى.");
    } finally {
      if (id === requestId.current) setPending(false);
    }
  }

  useEffect(() => {
    void load();
    // على الموبايل زر «عرض التقرير» داخل الستارة: تغيير الفرع في الأعلى يكفي وحده.
  }, [session, isPhoneUi() ? branchId : ""]);

  return (
    <section className="card settings-screen profit-loss" dir="rtl" aria-label="تقرير الربح والخسارة">
      <ScreenHeader title="تقرير الربح والخسارة" onBack={onBack} />
      <FloatingFilters
        className="profit-loss-filters"
        active={dateFrom !== today() || dateTo !== today() || !!branchId}
        summary={periodText(dateFrom, dateTo, today())}
        resetKey={`${report?.from}|${report?.to}|${report?.branchLabel}`}
        onSubmit={() => void load()}
        lead={<>
          <label>من
            <DateInput aria-label="من تاريخ" value={dateFrom} onChange={(event) => setDateFrom(event.target.value)} />
          </label>
          <label>إلى
            <DateInput aria-label="إلى تاريخ" value={dateTo} onChange={(event) => setDateTo(event.target.value)} />
          </label>
        </>}
        main={
          <label>الفرع
            <select aria-label="الفرع" value={branchId} onChange={(event) => setBranchId(event.target.value)}>
              <option value="">الكل</option>
              {branches.map((branch) => <option key={branch.branchId} value={branch.branchId}>{branch.branchName}</option>)}
            </select>
          </label>
        }
      >
        <button className="primary-button floating-wide" type="submit" disabled={pending}>{pending ? "جاري الحساب…" : "عرض التقرير"}</button>
      </FloatingFilters>
      {message ? <p className="form-error" role="alert">{message}</p> : null}
      {report ? <ProfitLossBody report={report} onFixedCosts={onFixedCosts} /> : pending ? <WaitingText className="profit-loss-muted">جاري الحساب…</WaitingText> : null}
    </section>
  );
}

function ProfitLossBody({ report, onFixedCosts }: { report: ProfitLossReport; onFixedCosts?: () => void }) {
  const tone = resultTone(report.result);
  const headline = report.result === "ربح" ? `ربح ₪ ${money(report.netProfit)}`
    : report.result === "خسارة" ? `خسارة ₪ ${money(-report.netProfit)}`
    : report.result === "تعادل" ? `تعادل (₪ ${money(report.netProfit)})`
    : "لا بيانات";
  return (
    <div className="profit-loss-body">
      <div className="profit-loss-top">
      <div className={`profit-loss-result ${tone}`} role="status">
        <span>{report.branchLabel} · {report.from} → {report.to} ({report.days} يوم)</span>
        <strong>{headline}</strong>
        <small>صافي اليوم الواحد: ₪ {money(report.netPerDay)}</small>
      </div>

      <div className="profit-loss-recommendation">
        <strong>التوصية</strong>
        <p>{report.recommendation}</p>
        {report.actions.length ? <ul>{report.actions.map((action) => <li key={action}>{action}</li>)}</ul> : null}
      </div>
      </div>

      <div className="profit-loss-figures">
        <Figure label="المبيعات" value={report.sales} hint={`${report.saleCount} فاتورة · ₪ ${money(report.salesPerDay)} يومياً`} />
        <Figure label="تكلفة البضاعة" value={report.costOfGoods} />
        <Figure label="مجمل الربح" value={report.grossProfit} hint={report.grossMarginPercent == null ? undefined : `هامش ${report.grossMarginPercent}%`} />
        <Figure label="المصاريف" value={report.totalExpenses} hint={`₪ ${money(report.expensesPerDay)} يومياً`} />
        <Figure label="نقطة التعادل اليومية" value={report.breakEvenSalesPerDay} hint="مبيعات يومية تغطي المصاريف" />
      </div>

      <div className={report.branchRows.length > 1 && !report.wages?.length ? "profit-loss-columns has-branches" : "profit-loss-columns"}>
        <div className="profit-loss-panel">
          <strong>سبب النتيجة</strong>
          <ul>{report.reasons.map((reason) => <li key={reason}>{reason}</li>)}</ul>
        </div>
        <div className="profit-loss-panel">
          <div className="profit-loss-panel-title">
            <strong>المصاريف</strong>
            {onFixedCosts ? <button className="ghost-button" type="button" onClick={onFixedCosts}>التكاليف الثابتة</button> : null}
          </div>
          {report.expenses.length === 0 ? <p className="profit-loss-muted">لا مصاريف مسجلة.</p> : (
            <table>
              <thead><tr><th>البند</th><th>النوع</th><th>يومياً</th><th>للفترة</th></tr></thead>
              <tbody>
                {report.expenses.map((expense) => (
                  <tr key={`${expense.kind}-${expense.name}`} title={expense.basis}>
                    <td>{expense.name}{expense.kind !== "ثابتة" && expense.basis ? <small>{expense.basis.split(" (")[0]}</small> : null}</td>
                    <td>{expense.kind}</td>
                    <td>₪ {money(expense.perDay)}</td>
                    <td>₪ {money(expense.amount)}</td>
                  </tr>
                ))}
              </tbody>
              <tfoot><tr><td colSpan={2}>المجموع</td><td>₪ {money(report.expensesPerDay)}</td><td>₪ {money(report.totalExpenses)}</td></tr></tfoot>
            </table>
          )}
          {report.variableBasis ? <p className="profit-loss-muted">{report.variableBasis}</p> : null}
        </div>
        {report.wages?.length ? (
          <div className="profit-loss-panel">
            <strong>الرواتب واليوميات حسب الدوام</strong>
            <table>
              <thead><tr><th>الموظف</th><th>طبيعة العمل</th><th>العمل</th><th>التكلفة</th></tr></thead>
              <tbody>
                {report.wages.map((wage) => (
                  <tr key={`${wage.employeeName}-${wage.type}-${wage.rate}`}>
                    <td>{wage.employeeName}</td>
                    <td>{payText({ payType: wage.type === "Hourly" || wage.type === "Daily" ? wage.type : "Monthly", amount: wage.rate })}</td>
                    <td>{wage.hours == null ? `${wage.days} يوم` : `${wage.hours} ساعة`}</td>
                    <td>₪ {money(wage.amount)}</td>
                  </tr>
                ))}
              </tbody>
              <tfoot><tr><td colSpan={3}>المجموع</td><td>₪ {money(report.wages.reduce((sum, wage) => sum + wage.amount, 0))}</td></tr></tfoot>
            </table>
          </div>
        ) : null}
        {report.branchRows.length > 1 ? (
          <div className="profit-loss-panel">
            <strong>حسب الفرع</strong>
            <table>
              <thead><tr><th>الفرع</th><th>المبيعات</th><th>مجمل الربح</th><th>المصاريف</th><th>الصافي</th></tr></thead>
              <tbody>
                {report.branchRows.map((row) => (
                  <tr key={row.branchId}>
                    <td>{row.branchName}</td>
                    <td>₪ {money(row.sales)}</td>
                    <td>₪ {money(row.grossProfit)}</td>
                    <td>₪ {money(row.expenses)}</td>
                    <td className={row.net < 0 ? "is-loss" : "is-profit"}>₪ {money(row.net)}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        ) : null}
      </div>


      {report.notes.length ? (
        <div className="profit-loss-notes">
          {report.notes.map((note) => <p key={note}>{note}</p>)}
        </div>
      ) : null}
    </div>
  );
}

function Figure({ label, value, hint }: { label: string; value: number | null; hint?: string }) {
  return (
    <div className="profit-loss-figure">
      <span>{label}</span>
      <strong>₪ {money(value)}</strong>
      {hint ? <small>{hint}</small> : null}
    </div>
  );
}
