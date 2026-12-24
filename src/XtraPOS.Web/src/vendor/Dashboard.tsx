import { useCallback, useEffect, useState } from "react";
import { formatDateTime } from "../dateFormat";
import { money } from "../portal/money";
import { vendorPortal, type Dashboard as DashboardData, type MoneyTotal, type Payment } from "./api";
import { ReasonDialog, Rows, type Fail } from "./parts";

const paymentStatus: Record<string, string> = {
  Created: "لم تُفتح", Pending: "بانتظار الدفع", Paid: "مدفوعة", Failed: "لم تكتمل", Review: "تحتاج مراجعة", RefundPending: "استرداد جارٍ", Refunded: "مستردة", Disputed: "نزاع",
};

const orderType: Record<string, string> = { New: "جديد", Renewal: "تجديد", Upgrade: "زيادة" };

/** سبب المراجعة من الخادم: رمز، ومعه أحياناً القيمة التي وصلت. */
function reviewText(reason: string, currency: string): string {
  const [code, value] = reason.split(" ");
  switch (code) {
    case "AMOUNT": return value ? `وصل مبلغ مختلف: ${money(Number(value), currency)}` : "وصل مبلغ مختلف";
    case "CURRENCY": return `وصلت عملة مختلفة: ${value ?? ""}`;
    case "DUPLICATE": return "دفعة ثانية للطلب نفسه: استردّها";
    case "ORDER": return "الدفعة تخص طلباً آخر";
    case "REFERENCE": return "مرجع الدفعة مختلف";
    case "DOMAIN": return "دفعة تجريبية وليست حقيقية";
    case "NO_TRANSACTION": return "بلا رقم معاملة";
    default: return reason;
  }
}

function Totals({ title, rows }: { title: string; rows: MoneyTotal[] }) {
  return (
    <div className="vendor-tile">
      <span>{title}</span>
      {rows.length ? rows.map((row) => <strong key={row.currency}>{money(row.amountMinor, row.currency)}</strong>) : <strong>0</strong>}
    </div>
  );
}

export function Dashboard({ onError, onPayments }: { onError: Fail; onPayments: (status: string) => void }) {
  const [data, setData] = useState<DashboardData | null>(null);
  const load = useCallback(() => {
    vendorPortal.dashboard().then(setData).catch((error: unknown) => onError(error, "تعذر قراءة الملخص."));
  }, [onError]);
  useEffect(load, [load]);
  if (!data) return <p className="form-notice">جاري التحميل…</p>;
  const { totals } = data;
  const missing = data.readiness.filter((item) => !item.ready);
  return (
    <>
      {data.alerts.length ? (
        <section className="vendor-section">
          <h2 className="section-title">تنبيهات تحتاجك</h2>
          <Rows rows={data.alerts} id={(row) => row.alertKey} empty="" columns={[
            { label: "التنبيه", cell: (row) => row.message },
            { label: "الوقت", cell: (row) => formatDateTime(row.createdAt) },
            { label: "", cell: (row) => <button type="button" className="ghost-button" onClick={() => void vendorPortal.resolveAlert(row.alertKey).then(load).catch((error: unknown) => onError(error, "تعذر إغلاق التنبيه."))}>تمت معالجته</button> },
          ]} />
        </section>
      ) : null}
      <section className="vendor-section">
        <h2 className="section-title">الاشتراكات</h2>
        <div className="vendor-tiles">
          {([["فعّالة", totals.active], ["تنتهي خلال 30 يوماً", totals.nearExpiry], ["منتهية", totals.expired], ["بانتظار التفعيل", totals.unused], ["موقوفة", totals.suspended]] as Array<[string, number]>).map(([label, value]) => (
            <div className="vendor-tile" key={label}><span>{label}</span><strong>{value}</strong></div>
          ))}
        </div>
      </section>
      <section className="vendor-section">
        <h2 className="section-title">المبيعات</h2>
        <div className="vendor-tiles">
          <Totals title="هذا الشهر" rows={totals.month} />
          <Totals title="هذه السنة" rows={totals.year} />
          {Object.entries(totals.payments).map(([status, count]) => (
            <button type="button" className="vendor-tile" key={status} onClick={() => onPayments(status)}><span>{paymentStatus[status] ?? status}</span><strong>{count}</strong></button>
          ))}
          <div className="vendor-tile"><span>مدفوعة بلا ترخيص بعد</span><strong>{totals.waitingLicense}</strong></div>
        </div>
      </section>
      <section className="vendor-section">
        <h2 className="section-title">{missing.length ? "ما ينقص قبل فتح البيع" : "البيع جاهز"}</h2>
        <ul className="vendor-ready">
          {data.readiness.map((item) => <li key={item.key} className={item.ready ? "is-ready" : ""}><span aria-hidden="true">{item.ready ? "✓" : "○"}</span>{item.title}<small>{item.ready ? "جاهز" : "ناقص"}</small></li>)}
        </ul>
      </section>
    </>
  );
}

type Action = "accept" | "refund" | "dispute" | "undispute";
const actionText: Record<Action, { button: string; title: string; text: string }> = {
  accept: { button: "قبول الدفعة", title: "قبول الدفعة وإصدار الترخيص", text: "راجع المبلغ في حساب لحظة أولاً. القبول يكمل الطلب ويصدر ترخيصه." },
  refund: { button: "استرداد", title: "استرداد المبلغ", text: "يُعاد المبلغ كاملاً إلى العميل عبر لحظة، ولا يمكن التراجع. الترخيص لا يتوقف وحده." },
  dispute: { button: "نزاع", title: "تسجيل نزاع", text: "تُعلَّم الدفعة بأنها محل نزاع حتى تُغلقه." },
  undispute: { button: "إغلاق النزاع", title: "إغلاق النزاع", text: "تعود الدفعة إلى حالتها المدفوعة." },
};

export function Payments({ initialStatus, onError }: { initialStatus: string; onError: Fail }) {
  const [status, setStatus] = useState(initialStatus);
  const [rows, setRows] = useState<Payment[] | null>(null);
  const [asking, setAsking] = useState<{ payment: Payment; action: Action } | null>(null);
  const load = useCallback(() => {
    vendorPortal.payments(status).then(setRows).catch((error: unknown) => onError(error, "تعذر قراءة المدفوعات."));
  }, [onError, status]);
  useEffect(load, [load]);

  const actions = (payment: Payment): Action[] =>
    payment.status === "Paid" ? ["refund", "dispute"] : payment.status === "Review" ? ["accept", "refund"] : payment.status === "Disputed" ? ["undispute", "refund"] : [];

  return (
    <section className="vendor-section">
      <div className="vendor-section-head">
        <h2 className="section-title">المدفوعات</h2>
        <label className="field vendor-filter">
          <span className="vendor-sr">الحالة</span>
          <select value={status} onChange={(event) => { setRows(null); setStatus(event.target.value); }}>
            <option value="">كل الحالات</option>
            {Object.entries(paymentStatus).map(([value, label]) => <option key={value} value={value}>{label}</option>)}
          </select>
        </label>
      </div>
      <Rows rows={rows} id={(row) => row.paymentId} empty="لا مدفوعات." columns={[
        { label: "الطلب", cell: (row) => <><strong>{row.companyName}</strong><div className="vendor-muted">#{row.orderNumber} · {orderType[row.orderType] ?? row.orderType}</div></> },
        { label: "المبلغ", cell: (row) => <strong>{money(row.amountMinor, row.currency)}</strong> },
        { label: "الحالة", cell: (row) => <>{paymentStatus[row.status] ?? row.status}{row.reviewReason ? <div className="vendor-muted">{reviewText(row.reviewReason, row.currency)}</div> : null}{row.fulfillmentError ? <div className="vendor-muted">الترخيص لم يصدر بعد: {row.fulfillmentError}</div> : null}</> },
        { label: "الوقت", cell: (row) => formatDateTime(row.paidAt ?? row.createdAt) },
        { label: "الهاتف", cell: (row) => <bdi dir="ltr">{row.phone ?? "—"}</bdi> },
        { label: "مرجع لحظة", cell: (row) => <bdi dir="ltr" className="vendor-reference">{row.reference}</bdi> },
        { label: "", cell: (row) => (
          <div className="vendor-actions">
            {["Pending", "Failed", "RefundPending"].includes(row.status) ? <button type="button" className="ghost-button" onClick={() => void vendorPortal.paymentAction(row.paymentId, "check").then(load).catch((error: unknown) => onError(error, "تعذر الفحص."))}>فحص الآن</button> : null}
            {actions(row).map((action) => <button key={action} type="button" className="ghost-button" onClick={() => setAsking({ payment: row, action })}>{actionText[action].button}</button>)}
          </div>
        ) },
      ]} />
      {asking ? (
        <ReasonDialog
          title={actionText[asking.action].title}
          text={`${asking.payment.companyName} · ${money(asking.payment.amountMinor, asking.payment.currency)}. ${actionText[asking.action].text}`}
          action={actionText[asking.action].button}
          danger={asking.action === "refund"}
          onClose={() => setAsking(null)}
          onConfirm={async (reason) => {
            try {
              await vendorPortal.paymentAction(asking.payment.paymentId, asking.action, reason);
              load();
            } catch (error) {
              onError(error, "تعذر تنفيذ الطلب.");
            }
            setAsking(null);
          }}
        />
      ) : null}
    </section>
  );
}
