import { ChevronLeft } from "lucide-react";
import type { ReactNode } from "react";
import type { PayrollAccount, PayrollPayment, PayrollSlip } from "../api/payroll";
import { stampIn } from "../attendance/attendanceRules";
import { formatDate } from "../dateFormat";
import { allowanceText, ACK_TEXT, METHOD_TEXT, money, PAYMENT_TEXT, periodText, shekel, signedMoney } from "../payroll/payrollRules";

const slipState = (slip: PayrollSlip) => (slip.status === "Cancelled" ? { text: "ملغاة", tone: "" } : slip.paid >= slip.net ? { text: "مدفوعة", tone: "is-done" } : slip.paid > 0 ? { text: `دُفع منها ${money(slip.paid)}`, tone: "is-unable" } : { text: "غير مدفوعة", tone: "is-late" });
function paymentState(payment: PayrollPayment) {
  if (payment.status === "Reversed") return { text: "معكوسة", tone: "" };
  if (payment.status === "Pending") return { text: "بانتظار التأكيد", tone: "is-unable" };
  if (payment.ack === "Pending") return { text: "مدفوع بانتظار التوقيع", tone: "is-unable" };
  return payment.ack && ACK_TEXT[payment.ack] ? { text: ACK_TEXT[payment.ack], tone: payment.ack === "Signed" || payment.ack === "Paper" ? "is-done" : "is-late" } : { text: "مدفوعة", tone: "is-done" };
}

function Section({ title, tools, children }: { title: string; tools?: ReactNode; children: ReactNode }) {
  return <section className="daily-panel payroll-section"><header><h3>{title}</h3>{tools}</header>{children}</section>;
}

export interface AccountTools {
  slip?: (slip: PayrollSlip) => ReactNode;
  payment?: (payment: PayrollPayment) => ReactNode;
  item?: (item: PayrollAccount["items"][number]) => ReactNode;
  advance?: (advance: PayrollAccount["advances"][number]) => ReactNode;
  allowance?: (allowance: PayrollAccount["allowances"][number]) => ReactNode;
  leave?: (leave: PayrollAccount["leaves"][number]) => ReactNode;
  excuse?: (excuse: { date: string; note: string | null; by: string }) => ReactNode;
}

/** حساب موظف واحد: للمسؤول ولصاحبه نفسه. الأزرار لمن له صلاحيتها فقط. */
export function PayrollAccountView({ account, tools = {}, onDocument }: { account: PayrollAccount; tools?: AccountTools; onDocument: (id: string) => void }) {
  const { slips, payments, items, advances, allowances, leaves, timeZone } = account;
  const row = (key: string, main: ReactNode, facts: ReactNode, amount: ReactNode, documentId?: string | null, side?: ReactNode, off = false) => (
    <li key={key} className={off ? "payroll-row is-off" : "payroll-row"}>
      {documentId ? (
        <button type="button" className="payroll-row-main" onClick={() => onDocument(documentId)}><span><strong>{main}</strong><small>{facts}</small></span><b>{amount}</b><ChevronLeft aria-hidden="true" /></button>
      ) : <div className="payroll-row-main"><span><strong>{main}</strong><small>{facts}</small></span><b>{amount}</b></div>}
      {side ? <div className="payroll-row-tools">{side}</div> : null}
    </li>
  );
  return (
    <>
      <Section title="القسائم">
        {slips.length ? <ul className="payroll-rows">{slips.map((slip) => { const state = slipState(slip); return row(slip.id, <>قسيمة {slip.number} <span className={`daily-state ${state.tone}`}>{state.text}</span></>, <>{periodText(slip.from, slip.to)}{slip.cancelReason ? ` · ${slip.cancelReason}` : ""}</>, shekel(slip.net), slip.documentId, tools.slip?.(slip), slip.status === "Cancelled"); })}</ul> : <p className="payroll-note">لا قسائم معتمدة بعد.</p>}
      </Section>
      <Section title="الدفعات">
        {payments.length ? <ul className="payroll-rows">{payments.map((payment) => { const state = paymentState(payment); return row(payment.id, <>{PAYMENT_TEXT[payment.kind]} {payment.number} <span className={`daily-state ${state.tone}`}>{state.text}</span></>, <>{stampIn(payment.at, timeZone)} · {METHOD_TEXT[payment.method]} · {payment.by}{payment.branch ? ` · ${payment.branch}` : ""}{payment.note ? ` · ${payment.note}` : ""}{payment.reverseReason ? ` · عُكست: ${payment.reverseReason}` : ""}</>, shekel(payment.amount), payment.documentId, tools.payment?.(payment), payment.status === "Reversed"); })}</ul> : <p className="payroll-note">لا دفعات بعد.</p>}
      </Section>
      {advances.length ? <Section title="السلف"><ul className="payroll-rows">{advances.map((advance) => row(advance.id, <>{advance.opening ? "سلفة سابقة" : `سلفة ${formatDate(advance.givenOn)}`}</>, <>أصلها {money(advance.amount)} · {advance.installment ? `${money(advance.installment)} من كل قسيمة` : "كاملة من أول قسيمة"} من {formatDate(advance.repayFrom)}{advance.note ? ` · ${advance.note}` : ""}</>, <>باقٍ {shekel(advance.remaining)}</>, null, tools.advance?.(advance)))}</ul></Section> : null}
      {items.length ? <Section title="إضافات وخصميات لم تدخل قسيمة"><ul className="payroll-rows">{items.map((item) => row(item.id, <>{item.label} {item.status === "Proposed" ? <span className="daily-state is-unable">بانتظار الاعتماد</span> : null}</>, <>{formatDate(item.date)} · {item.createdBy}{item.remaining !== item.amount ? ` · من أصل ${money(item.amount)}` : ""}</>, signedMoney(item.adds ? item.remaining : -item.remaining), null, tools.item?.(item)))}</ul></Section> : null}
      {allowances.length ? <Section title="العلاوات الشهرية"><ul className="payroll-rows">{allowances.map((entry) => row(entry.id, entry.label, <>من {formatDate(entry.from)}{entry.to ? ` إلى ${formatDate(entry.to)}` : ""}</>, allowanceText(entry.amount, entry.unit), null, tools.allowance?.(entry)))}</ul></Section> : null}
      {leaves.length ? <Section title="الإجازات"><ul className="payroll-rows">{leaves.map((leave) => row(leave.id, leave.label ?? (leave.paid ? "إجازة مدفوعة" : "إجازة غير مدفوعة"), <>{periodText(leave.from, leave.to)}{leave.hours ? ` · ${leave.hours} ساعات لليوم` : ""}{leave.note ? ` · ${leave.note}` : ""}</>, "", null, tools.leave?.(leave)))}</ul></Section> : null}
      {account.leaveBalances?.length ? <p className="payroll-note">{account.leaveBalances.map((balance) => `${balance.label}: باقٍ ${balance.left} من ${balance.days} يوم هذه السنة`).join(" · ")}</p> : null}
      {account.excuses?.length ? <Section title="أيام قُبل عذرها"><ul className="payroll-rows">{account.excuses.map((excuse) => row(excuse.date, formatDate(excuse.date), <>{excuse.note ?? "بلا ملاحظة"} · {excuse.by}</>, "", null, tools.excuse?.(excuse)))}</ul></Section> : null}
      {account.objections.length ? <Section title="الاعتراضات"><ul className="payroll-rows">{account.objections.map((entry) => row(entry.id, entry.note, entry.reply ? <>الرد ({entry.repliedBy}): {entry.reply}</> : "بانتظار الرد", "", entry.documentId))}</ul></Section> : null}
    </>
  );
}
