import { useEffect, useState } from "react";
import type { jaafarApi, JaafarPlan, JaafarPlanDay, JaafarPlanOrder } from "../api/jaafar";
import { formatDateTime, shortDate } from "../dateFormat";
import { WaitingText } from "./Waiting";

const weekdays = ["الأحد", "الاثنين", "الثلاثاء", "الأربعاء", "الخميس", "الجمعة", "السبت"];

const money = (value: number) => Math.round(value).toLocaleString("en-US");
const number = (value: number) => String(Math.round(value * 100) / 100);

function dayName(date: string): string {
  const [year, month, day] = date.split("-").map(Number);
  return `${weekdays[new Date(year, month - 1, day).getDay()]} ${shortDate(date)}`;
}

/** خطة الشراء: الخطة كما حُسبت، وبجانبها ما سُجّل فعلاً (فواتير التجار ودفعاتهم والمبيعات). للقراءة فقط. */
export function JaafarPlanView({ api }: { api: ReturnType<typeof jaafarApi> }) {
  const [plan, setPlan] = useState<JaafarPlan | null>(null);
  const [error, setError] = useState("");

  useEffect(() => {
    let active = true;
    api.plan()
      .then((loaded) => { if (active) setPlan(loaded); })
      .catch((caught: unknown) => { if (active) setError(caught instanceof Error ? caught.message : "تعذرت قراءة الخطة."); });
    return () => { active = false; };
  }, [api]);

  if (error) return <p className="form-error" role="alert">{error}</p>;
  if (!plan) return <WaitingText className="jaafar-hint">جاري قراءة الخطة…</WaitingText>;

  return (
    <div className="jaafar-panel jaafar-plan">
      <h2>{plan.title}</h2>
      <p className="jaafar-hint">آخر تحديث للخطة: {formatDateTime(plan.updatedAt)}</p>
      {plan.today > plan.to ? <p className="form-notice">انتهت مدة هذه الخطة يوم {dayName(plan.to)}.</p> : null}
      {plan.notes ? <p className="jaafar-hint">{plan.notes}</p> : null}

      <h3>التجار: المخطط والمسجل</h3>
      <p className="jaafar-hint">«فواتيره» و«دفعنا له» كل ما سُجّل للتاجر في البرنامج منذ {dayName(plan.from)}.</p>
      <ul className="jaafar-plan-suppliers">
        {plan.suppliers.map((supplier) => (
          <li key={supplier.supplier}>
            <strong>{supplier.supplier}</strong>
            <dl>
              <div><dt>المخطط</dt><dd>{money(supplier.planned)}</dd></div>
              {supplier.invoiced === null ? <div><dt>لا يُتابع، بلا حساب تاجر</dt></div> : (
                <>
                  <div><dt>فواتيره</dt><dd>{money(supplier.invoiced)}</dd></div>
                  <div><dt>دفعنا له</dt><dd>{money(supplier.paid ?? 0)}</dd></div>
                </>
              )}
            </dl>
          </li>
        ))}
      </ul>

      <h3>يوم بيوم</h3>
      <div className="jaafar-plan-days">
        {plan.days.map((day) => <PlanDay key={day.date} day={day} today={plan.today} orders={plan.orders.filter((order) => order.date === day.date)} />)}
      </div>
    </div>
  );
}

function PlanDay({ day, today, orders }: { day: JaafarPlanDay; today: string; orders: JaafarPlanOrder[] }) {
  return (
    <details className={`jaafar-plan-day${day.date === today ? " is-today" : ""}`} open={day.date === today}>
      <summary>
        <strong>{dayName(day.date)}{day.date === today ? " (اليوم)" : ""}</strong>
        <span>نشتري {money(day.purchases)}</span>
        <span>ندفع {money(day.due)}</span>
      </summary>
      <dl>
        <div><dt>النقد أول اليوم</dt><dd>{money(day.opening)}</dd></div>
        <div><dt>النقد بعد الشراء والدفع</dt><dd className={day.closing < 0 ? "is-short" : undefined}>{money(day.closing)}</dd></div>
        <div><dt>يُتوقع أن يدخل بعده</dt><dd>{money(day.income)}</dd></div>
        {day.target === null ? null : <div><dt>المبيعات المتوقعة</dt><dd>{money(day.target)}</dd></div>}
        {day.sales === null ? null : <div><dt>{day.date === today ? "المبيعات الفعلية حتى الآن" : "المبيعات الفعلية"}</dt><dd>{money(day.sales)}</dd></div>}
      </dl>
      {day.dues.length > 0 ? (
        <>
          <h4>التزامات</h4>
          <dl>
            {day.dues.map((due) => (
              <div key={due.label}>
                <dt>{due.label}{due.paid ? <small>المدفوع منذ بداية الخطة: {money(due.paid)}</small> : null}</dt>
                <dd>{money(due.amount)}</dd>
              </div>
            ))}
          </dl>
        </>
      ) : null}
      {orders.map((order) => (
        <section key={order.supplier} aria-label={`طلبية ${order.supplier}`}>
          <h4><span>{order.supplier}</span><span>{money(order.amount)}</span></h4>
          <ul>
            {order.lines.map((line) => (
              <li key={`${line.number ?? ""}${line.item}`}>
                <span>{line.item}{line.stock === null ? null : <small>الرصيد يوم الخطة {number(line.stock)}{line.dailySales === null ? "" : `، معدل البيع اليومي ${number(line.dailySales)}`}</small>}</span>
                <b>{number(line.quantity)} {line.unit}</b>
              </li>
            ))}
          </ul>
        </section>
      ))}
      {orders.length === 0 ? <p className="jaafar-hint">لا شراء في هذا اليوم.</p> : null}
    </details>
  );
}
