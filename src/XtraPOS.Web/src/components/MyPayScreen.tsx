import { FileSignature, MessageSquareWarning } from "lucide-react";
import { useCallback, useEffect, useState } from "react";
import type { MySummary, PayrollAccount, PayrollClient } from "../api/payroll";
import { money, periodText, rateText, shekel, signedMoney, toSign } from "../payroll/payrollRules";
import type { DeviceSession } from "../types/setup";
import { formatDate } from "../dateFormat";
import { PayrollAccountView } from "./PayrollAccountView";
import { LoadState, ReasonDialog } from "./PayrollDialogs";
import { PayrollDocumentDialog } from "./PayrollDocumentDialog";
import { ScreenHeader } from "./ScreenHeader";
import { SuccessToast, type SuccessNotice } from "./SuccessToast";
import "./dailyTasks.css";
import "./payroll.css";
import { inBackground } from "./waitingActivity";

/** هل تظهر «مستحقاتي» لهذا الموظف، وكم سنداً ينتظر توقيعه. لا يُظهر شيئاً إن تعذر السؤال. */
export function useMyPay(client: PayrollClient) {
  const [summary, setSummary] = useState<MySummary | null>(null);
  const load = useCallback(() => inBackground(() => client.summary()).then(setSummary).catch(() => undefined), [client]);
  useEffect(() => { void load(); }, [load]);
  return { summary, load };
}

/** رمز السند الذي مسحه الموظف بهاتفه، ويُمحى من العنوان فوراً. */
export function takePayslipToken(): string | null {
  const url = new URL(window.location.href);
  const token = url.searchParams.get("payslip");
  if (!token) return null;
  url.searchParams.delete("payslip");
  window.history.replaceState(window.history.state, "", `${url.pathname}${url.search}${url.hash}`);
  return token;
}

/** «مستحقاتي»: حساب الموظف نفسه وحده، وسنداته التي تنتظر توقيعه أولاً. */
export function MyPayScreen({ session, client, token, onBack }: { session: DeviceSession; client: PayrollClient; token?: string | null; onBack: () => void }) {
  const [account, setAccount] = useState<PayrollAccount | null>(null);
  const [error, setError] = useState("");
  const [opened, setOpened] = useState<string | null>(null);
  const [objecting, setObjecting] = useState(false);
  const [toast, setToast] = useState<SuccessNotice | null>(null);
  const load = useCallback(async () => {
    setError("");
    try { setAccount(await client.mine()); } catch (failure) { setError(failure instanceof Error ? failure.message : "تعذر تحميل مستحقاتك."); }
  }, [client]);
  useEffect(() => { void load(); }, [load]);
  const [linkError, setLinkError] = useState("");
  useEffect(() => {
    if (token) void client.openLink(token).then((link) => setOpened(link.documentId)).catch((failure: unknown) => setLinkError(failure instanceof Error ? failure.message : "تعذر فتح السند."));
  }, [client, token]);

  const waiting = account ? toSign(account.payments) : [];
  const draft = account?.person.draft;
  return (
    <section className="card settings-screen daily-screen payroll-screen" dir="rtl">
      <ScreenHeader title="مستحقاتي" onBack={onBack} />
      {linkError ? <p className="form-error" role="alert">{linkError}</p> : null}
      <LoadState error={error} loading={!account} onRetry={() => void load()} />
      {account && draft ? (
        <>
          {waiting.map((payment) => (
            <button key={payment.id} type="button" className="payroll-sign-card" onClick={() => setOpened(payment.documentId)}>
              <FileSignature aria-hidden="true" /><span><strong>وقّع استلام {money(payment.amount)} ₪</strong><small>سند رقم {payment.number} · سجّله {payment.by}</small></span>
            </button>
          ))}
          <div className="payroll-hero">
            <div><small>لي الآن (معتمد)</small><b>{shekel(account.person.unpaid)}</b></div>
            <div><small>يتراكم حتى اليوم</small><b>{shekel(draft.net)}</b></div>
            {account.person.advances ? <div><small>باقي السلف عليّ</small><b>{shekel(account.person.advances)}</b></div> : null}
          </div>
          {!account.started ? <p className="attendance-notice is-waiting">{account.startDate ? `يبدأ احتساب المستحقات من ${formatDate(account.startDate)}.` : "لم يبدأ احتساب المستحقات بعد."}</p> : null}
          {draft.lines.length ? (
            <details className="daily-panel payroll-running">
              <summary>كيف حُسب ما يتراكم؟</summary>
              <p className="payroll-note">{periodText(draft.from, draft.to)} · {rateText(account.person.payType, account.person.rate)}{draft.hours ? ` · ${money(draft.hours)} ساعة` : ""}. تقدير يتغير حتى يُعتمد.</p>
              <ul className="payroll-lines">{draft.lines.map((line, index) => <li key={index} className={line.amount < 0 ? "is-minus" : undefined}><span>{line.label}{line.quantity != null && line.rate != null && line.quantity !== 1 ? <small>{Math.round(line.quantity * 100) / 100} × {money(line.rate)}</small> : null}</span><b>{signedMoney(line.amount)}</b></li>)}</ul>
              {account.person.problems.length ? <ul className="payroll-problems">{account.person.problems.map((problem) => <li key={problem}>{problem}</li>)}</ul> : null}
            </details>
          ) : null}
          <PayrollAccountView account={account} onDocument={setOpened} />
          <button type="button" className="ghost-button payroll-object" onClick={() => setObjecting(true)}><MessageSquareWarning aria-hidden="true" />لدي اعتراض على حسابي</button>
        </>
      ) : null}
      {opened ? <PayrollDocumentDialog key={opened} session={session} client={client} id={opened} self onChanged={() => void load()} onClose={() => setOpened(null)} /> : null}
      {objecting ? <ReasonDialog title="اعتراض على حسابي" label="ملاحظتك" action="إرسال" hint="تصل لمن يعتمد الرواتب، ويظهر رده هنا." onClose={() => setObjecting(false)} onSave={async (note) => { await client.respond(null, "objection", note); setObjecting(false); setToast({ id: Date.now(), title: "وصل اعتراضك" }); await load(); }} /> : null}
      <SuccessToast notice={toast} onClose={() => setToast(null)} />
    </section>
  );
}
