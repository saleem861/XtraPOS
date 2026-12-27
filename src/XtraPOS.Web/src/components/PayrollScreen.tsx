import { Banknote, CheckCheck, FileSpreadsheet, HandCoins, Printer, RefreshCw } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { createAttendanceClient } from "../api/attendance";
import { createPayrollClient, type ArchiveFilter, type ArchiveRow, type PayrollAccount, type PayrollClient, type PayrollCurrent, type PayrollPayment, type PayrollPerson, type PayrollSettings, type PayrollWaiting, type PaymentKind } from "../api/payroll";
import { dayIn, stampIn } from "../attendance/attendanceRules";
import { formatDate } from "../dateFormat";
import { ACK_TEXT, archiveState, isClean, LOG_TEXT, METHOD_TEXT, money, PAYMENT_TEXT, payrollReport, periodText, rateText, shekel, stateOf } from "../payroll/payrollRules";
import type { CurrentUser, DeviceSession } from "../types/setup";
import type { PrintReport } from "../attendance/attendancePrint";
import { Dialog, useSaving } from "./AttendanceDialogs";
import { downloadReport, printReport } from "./AttendanceTable";
import { newRequestId } from "./CashTransferDialogs";
import { DateInput } from "./DateInput";
import { FloatingFilters } from "./FloatingFilters";
import { PayrollAccountView } from "./PayrollAccountView";
import { AdvanceDialog, AllowanceDialog, AmountField, DialogActions, DraftDialog, ItemDialog, JobDialog, LeaveDialog, LoadState, PayDialog, ReasonDialog } from "./PayrollDialogs";
import { PayrollDocumentDialog } from "./PayrollDocumentDialog";
import { ScreenHeader } from "./ScreenHeader";
import { SuccessToast, type SuccessNotice } from "./SuccessToast";
import "./attendance.css";
import "./dailyTasks.css";
import "./payroll.css";

type Tab = "current" | "pay" | "account" | "archive" | "settings";
const TABS: { tab: Tab; label: string }[] = [
  { tab: "current", label: "المستحقات الحالية" }, { tab: "pay", label: "دفع المستحقات" }, { tab: "account", label: "الحساب المالي للموظف" }, { tab: "archive", label: "القسائم والتوقيعات" }, { tab: "settings", label: "الإعدادات" },
];
const messageOf = (failure: unknown) => (failure instanceof Error ? failure.message : "تعذر تنفيذ الطلب.");

type Can = Record<"prepare" | "approve" | "pay" | "advances" | "settings" | "audit", boolean>;

interface Shared {
  session: DeviceSession;
  client: PayrollClient;
  can: Can;
  me: string;
  data: PayrollCurrent;
  /** يعيد القراءة بعد كل عملية، ويعرض ما تم. */
  done: (title?: string, detail?: string) => void;
  openDocument: (id: string) => void;
}

/** «الرواتب والمستحقات»: المستحق ثم الاعتماد ثم الدفع ثم توقيع الموظف، كل خطوة وحدها. */
export function PayrollScreen({ session, user, onBack }: { session: DeviceSession; user: CurrentUser; onBack: () => void }) {
  const client = useMemo(() => createPayrollClient(session), [session]);
  const has = (code: string) => user.permissions.includes("System.Administer") || user.permissions.includes(`Payroll.${code}`);
  const can: Can = { prepare: has("Prepare"), approve: has("Approve"), pay: has("Pay"), advances: has("Advances"), settings: has("Settings"), audit: has("Audit") };
  const [tab, setTab] = useState<Tab>("current");
  const [through, setThrough] = useState("");
  const [data, setData] = useState<PayrollCurrent | null>(null);
  const [waiting, setWaiting] = useState<PayrollWaiting | null>(null);
  const [error, setError] = useState("");
  const [stamp, setStamp] = useState(0);
  const [employee, setEmployee] = useState("");
  const [opened, setOpened] = useState<string | null>(null);
  const [toast, setToast] = useState<SuccessNotice | null>(null);
  const asked = useRef(0);

  const load = useCallback(async () => {
    const turn = ++asked.current;
    setError("");
    try {
      const [current, open] = await Promise.all([client.current(through || undefined), client.waiting()]);
      if (turn !== asked.current) return;
      setData(current);
      setWaiting(open);
    } catch (failure) {
      if (turn === asked.current) setError(messageOf(failure));
    }
  }, [client, through]);
  useEffect(() => { void load(); }, [load, stamp]);

  const done = (title?: string, detail?: string) => {
    if (title) setToast({ id: Date.now(), title, detail });
    setStamp((value) => value + 1);
  };
  const shared = data ? { session, client, can, me: data.me, data, done, openDocument: setOpened } : null;
  return (
    <section className="card settings-screen daily-screen payroll-screen is-manage" dir="rtl">
      <ScreenHeader title="الرواتب والمستحقات" onBack={onBack} />
      <nav className="payroll-tabs" aria-label="أقسام الرواتب">
        {TABS.map((entry) => <button key={entry.tab} type="button" aria-current={tab === entry.tab ? "page" : undefined} onClick={() => setTab(entry.tab)}>{entry.label}</button>)}
      </nav>
      <LoadState error={error} loading={!data} onRetry={() => void load()} />
      {shared ? (
        <>
          {tab === "current" ? <CurrentTab {...shared} waiting={waiting} through={through} onThrough={setThrough} onAccount={(id) => { setEmployee(id); setTab("account"); }} onArchive={() => setTab("archive")} onPayTab={() => setTab("pay")} /> : null}
          {tab === "pay" ? <PayTab {...shared} /> : null}
          {tab === "account" ? <AccountTab {...shared} employee={employee} stamp={stamp} onEmployee={setEmployee} /> : null}
          {tab === "archive" ? <ArchiveTab {...shared} stamp={stamp} /> : null}
          {tab === "settings" ? <SettingsTab {...shared} /> : null}
        </>
      ) : null}
      {opened ? <PayrollDocumentDialog key={opened} session={session} client={client} id={opened} self={false} powers={can} onChanged={() => done()} onClose={() => setOpened(null)} /> : null}
      <SuccessToast notice={toast} onClose={() => setToast(null)} />
    </section>
  );
}

function StartNotice({ data }: { data: PayrollCurrent }) {
  if (data.started) return null;
  return <p className="attendance-notice is-waiting">{data.startDate ? `تبدأ الرواتب من ${formatDate(data.startDate)}. ما قبله لا يُحسب ولا يُنقل، ويمكنك من الآن إكمال «طبيعة العمل» وصرف السلف.` : "حدد «تاريخ البداية» من الإعدادات ليبدأ الاحتساب."}</p>;
}

function CurrentTab({ session, client, can, me, data, waiting, done, openDocument, through, onThrough, onAccount, onArchive, onPayTab }: Shared & {
  waiting: PayrollWaiting | null; through: string; onThrough: (day: string) => void; onAccount: (id: string) => void; onArchive: () => void; onPayTab: () => void;
}) {
  const [search, setSearch] = useState("");
  const [show, setShow] = useState("");
  const [picked, setPicked] = useState<ReadonlySet<string>>(new Set());
  const [opened, setOpened] = useState<PayrollPerson | null>(null);
  const [paying, setPaying] = useState<PayrollPerson | null>(null);
  const keys = useRef(new Map<string, string>());
  const { saving, error, setError, run } = useSaving();
  const people = data.people.filter((person) => (!search.trim() || `${person.name} ${person.number ?? ""}`.includes(search.trim())) && (!show || stateOf(person).state === show));
  const clean = people.filter((person) => isClean(person, me));
  const chosen = clean.filter((person) => picked.has(person.id));
  const { totals } = data;

  /** كل موظف اعتماد مستقل بمفتاحه: تعثر واحد لا يوقف الباقين ولا يكرر من نجح. */
  const approveMany = () => run(async () => {
    const failed: string[] = [];
    let approved = 0;
    for (const person of chosen) {
      const mark = `${person.id}|${data.through}|${person.draft.net}`;
      const key = keys.current.get(mark) ?? newRequestId();
      keys.current.set(mark, key);
      try {
        await client.approve({ key, employeeId: person.id, through: data.through, net: person.draft.net });
        approved += 1;
      } catch (failure) {
        failed.push(`${person.name}: ${messageOf(failure)}`);
      }
    }
    setPicked(new Set());
    done(approved ? "اعتُمدت المستحقات" : undefined, `${approved} من ${chosen.length}`);
    if (failed.length) setError(failed.join(" — "));
  });
  const toggle = (id: string) => setPicked((current) => { const next = new Set(current); if (!next.delete(id)) next.add(id); return next; });
  const tile = (label: string, value: string, tone: string, onClick?: () => void) => <button type="button" className={tone} disabled={!onClick} onClick={onClick}><small>{label}</small><b>{value}</b></button>;

  return (
    <>
      <FloatingFilters
        className="daily-filters"
        active={!!through || !!show}
        summary={`حتى ${formatDate(data.through)}`}
        resetKey={`${through}|${show}`}
        main={<label><span>بحث</span><input type="search" aria-label="بحث عن موظف" placeholder="اسم الموظف أو رقمه" value={search} onChange={(event) => setSearch(event.target.value)} /></label>}
      >
        <label><span>حتى تاريخ</span><DateInput aria-label="حتى تاريخ" value={through || data.through} max={data.today} onChange={(event) => onThrough(event.target.value)} /></label>
        <label><span>الحالة</span>
          <select aria-label="الحالة" value={show} onChange={(event) => setShow(event.target.value)}><option value="">الكل</option><option value="ready">جاهز للاعتماد</option><option value="review">يحتاج مراجعة</option><option value="unpaid">معتمد غير مدفوع</option><option value="running">يتراكم</option></select></label>
        <button type="button" className="ghost-button daily-refresh" onClick={() => done()}><RefreshCw aria-hidden="true" />تحديث</button>
      </FloatingFilters>
      <StartNotice data={data} />
      <div className="daily-tiles payroll-tiles" role="group" aria-label="ملخص المستحقات">
        {tile("غير معتمد", money(totals.unapproved), "")}
        {tile("معتمد غير مدفوع", money(totals.unpaid), totals.unpaid > 0 ? "is-unable" : "", onPayTab)}
        {tile("دُفع هذا الشهر", money(totals.paidThisMonth), "is-done")}
        {tile("بانتظار التوقيع", String(totals.unsigned), totals.unsigned ? "is-unable" : "", onArchive)}
        {tile("يحتاج مراجعة", String(totals.exceptions), totals.exceptions ? "is-late" : "", () => setShow(show === "review" ? "" : "review"))}
      </div>
      {waiting ? <WaitingBox client={client} can={can} me={me} waiting={waiting} done={done} openDocument={openDocument} /> : null}
      {can.approve && clean.length ? (
        <div className="payroll-bulk">
          <label className="payroll-check"><input type="checkbox" checked={chosen.length === clean.length} onChange={(event) => setPicked(new Set(event.target.checked ? clean.map((person) => person.id) : []))} />كل الجاهزين بلا ملاحظات ({clean.length})</label>
          <button type="button" className="primary-button" disabled={saving || !chosen.length} onClick={() => void approveMany()}><CheckCheck aria-hidden="true" />{saving ? "جارٍ الاعتماد…" : `اعتماد المحدد (${chosen.length}) · ${money(chosen.reduce((sum, person) => sum + person.draft.net, 0))} ₪`}</button>
        </div>
      ) : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {!people.length ? <p className="daily-empty">{data.people.length ? "لا أحد بهذا الاختيار." : "لا موظف محددة طبيعة عمله. حددها من «إدارة المستخدمين»."}</p> : null}
      <div className="payroll-people">
        {people.map((person) => {
          const { state, text } = stateOf(person);
          return (
            <article key={person.id} className={`payroll-person is-${state}`}>
              {can.approve && isClean(person, me) ? <input type="checkbox" aria-label={`تحديد ${person.name}`} checked={picked.has(person.id)} onChange={() => toggle(person.id)} /> : null}
              <button type="button" className="payroll-person-main" onClick={() => onAccount(person.id)}>
                <strong>{person.name} <span className={`daily-state ${state === "review" ? "is-late" : state === "ready" ? "is-draft" : state === "unpaid" ? "is-unable" : ""}`}>{text}</span></strong>
                <small>{rateText(person.payType, person.rate)}{person.draft.lines.length ? ` · ${periodText(person.draft.from, person.draft.to)}` : ""}</small>
                {person.problems.length ? <small className="payroll-problem">{person.problems[0]}{person.problems.length > 1 ? ` (+${person.problems.length - 1})` : ""}</small> : null}
              </button>
              <dl>
                <div><dt>غير معتمد</dt><dd>{shekel(person.draft.net)}</dd></div>
                {person.unpaid ? <div><dt>معتمد غير مدفوع</dt><dd>{shekel(person.unpaid)}</dd></div> : null}
                {person.advances ? <div><dt>سلف عليه</dt><dd>{shekel(person.advances)}</dd></div> : null}
              </dl>
              <div className="payroll-person-tools">
                {person.draft.lines.length || person.problems.length ? <button type="button" className="daily-action is-open" onClick={() => setOpened(person)}>{can.approve && person.draft.ready && person.id !== me ? "مراجعة واعتماد" : "التفاصيل"}</button> : null}
                {can.pay && person.unpaid > 0 ? <button type="button" className="daily-action" onClick={() => setPaying(person)}>دفع</button> : null}
              </div>
            </article>
          );
        })}
      </div>
      {data.people.length ? (
        <div className="daily-setup-new"><ReportButtons session={session} report={() => payrollReport(data)} /></div>
      ) : null}
      {opened ? <DraftDialog client={client} person={opened} through={data.through} me={me} canApprove={can.approve} canPay={can.pay} onClose={() => setOpened(null)}
        onApproved={(number, pay) => {
          const person = opened;
          setOpened(null);
          done("اعتُمد المستحق", `قسيمة رقم ${number}`);
          // المدفوع يُقرأ من الخادم بعد الاعتماد، لا من رقم الشاشة.
          if (pay) void client.account(person.id).then((account) => setPaying(account.person)).catch((failure: unknown) => setError(messageOf(failure)));
        }} /> : null}
      {paying ? <PayDialog client={client} employee={paying} unpaid={paying.unpaid} settings={data.settings} kinds={["Wage"]} onClose={() => setPaying(null)} onPaid={(payment, warning) => { setPaying(null); paid(payment, warning, done, openDocument); }} /> : null}
    </>
  );
}

function paid(payment: PayrollPayment, warning: string | null, done: Shared["done"], openDocument: Shared["openDocument"]) {
  done(payment.status === "Pending" ? "سُجّلت بانتظار تأكيد التحويل" : `دُفع ${money(payment.amount)} ₪`, warning ?? undefined);
  if (payment.documentId) openDocument(payment.documentId);
}

/** طباعة ما هو معروض أو تصديره إلى Excel. */
function ReportButtons({ session, name = "", report }: { session: DeviceSession; name?: string; report: () => PrintReport | Promise<PrintReport> }) {
  const { saving, error, run } = useSaving();
  return (
    <div className="payroll-reports">
      <button type="button" className="ghost-button" disabled={saving} onClick={() => void run(async () => printReport(await report()))}><Printer aria-hidden="true" />{name ? `طباعة ${name}` : "طباعة / PDF"}</button>
      <button type="button" className="ghost-button" disabled={saving} onClick={() => void run(async () => downloadReport(createAttendanceClient(session), await report()))}><FileSpreadsheet aria-hidden="true" />{name ? `Excel ${name}` : "Excel"}</button>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
    </div>
  );
}

/** ما ينتظر قراراً: بنود مقترحة، اعتراضات، تحويلات لم تُؤكَّد، وأخطاء جرار أُغلقت قديماً بـ«خصم من الراتب» بلا خصم فعلي. */
function WaitingBox({ client, can, me, waiting, done, openDocument }: Pick<Shared, "client" | "can" | "me" | "done" | "openDocument"> & { waiting: PayrollWaiting }) {
  const [asking, setAsking] = useState<{ title: string; label: string; action: string; optional?: boolean; hint?: string; save: (text: string) => Promise<unknown>; toast: string } | null>(null);
  const { saving, error, run } = useSaving();
  const { items, objections, payments, oldPayrollErrors } = waiting;
  if (!items.length && !objections.length && !payments.length && !oldPayrollErrors.length) return null;
  return (
    <section className="daily-panel payroll-section payroll-waiting">
      <header><h3>ينتظر قراراً</h3></header>
      <ul className="payroll-rows">
        {items.map((item) => (
          <li key={item.id} className="payroll-row">
            <div className="payroll-row-main"><span><strong>{item.employeeName}: {item.label}</strong><small>{formatDate(item.date)} · أضافه {item.createdBy}</small></span><b>{shekel(item.adds ? item.remaining : -item.remaining)}</b></div>
            {can.approve && item.employeeId !== me ? <div className="payroll-row-tools">
              <button type="button" disabled={saving} onClick={() => void run(async () => { await client.decideItem(item.id, true); done("اعتُمد البند"); })}>اعتماد</button>
              <button type="button" onClick={() => setAsking({ title: "رفض البند", label: "السبب", action: "رفض", save: (note) => client.decideItem(item.id, false, note), toast: "رُفض البند" })}>رفض</button>
            </div> : null}
          </li>
        ))}
        {objections.map((entry) => (
          <li key={entry.id} className="payroll-row">
            <div className="payroll-row-main"><span><strong>اعتراض {entry.employeeName}</strong><small>{entry.note}</small></span></div>
            <div className="payroll-row-tools">
              {entry.documentId ? <button type="button" onClick={() => openDocument(entry.documentId!)}>المستند</button> : null}
              {can.approve ? <button type="button" onClick={() => setAsking({ title: `رد على ${entry.employeeName}`, label: "الرد", action: "إرسال", hint: entry.note, save: (reason) => client.reply(entry.id, reason), toast: "أُرسل الرد" })}>رد</button> : null}
            </div>
          </li>
        ))}
        {payments.map((payment) => (
          <li key={payment.id} className="payroll-row">
            <div className="payroll-row-main"><span><strong>{payment.method === "Bank" ? "تحويل لم يُؤكَّد" : "دفعة لم تكتمل"}: {payment.employeeName}</strong><small>{PAYMENT_TEXT[payment.kind]} {payment.number} · {payment.by}</small></span><b>{shekel(payment.amount)}</b></div>
            {can.pay ? <PendingPaymentTools client={client} payment={payment} ask={setAsking} /> : null}
          </li>
        ))}
      </ul>
      {oldPayrollErrors.length ? (
        <details>
          <summary>أخطاء جرار سُوّيت قديماً «خصم من الراتب» ({oldPayrollErrors.length})</summary>
          <p className="payroll-note">أُغلقت قبل هذا النظام ولم يُخصم منها شيء هنا. لا تُنقل تلقائياً. إن بقي منها شيء فأضفه «خصم آخر» من حساب الموظف.</p>
          <ul className="payroll-rows">{oldPayrollErrors.map((entry) => <li key={entry.id} className="payroll-row"><div className="payroll-row-main"><span><strong>{entry.employeeName}</strong><small>{formatDate(entry.at)}{entry.by ? ` · ${entry.by}` : ""}{entry.note ? ` · ${entry.note}` : ""}</small></span><b>{shekel(entry.amount)}</b></div></li>)}</ul>
        </details>
      ) : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {asking ? <ReasonDialog title={asking.title} label={asking.label} action={asking.action} hint={asking.hint} optional={asking.optional} onClose={() => setAsking(null)} onSave={async (text) => { await asking.save(text); setAsking(null); done(asking.toast); }} /> : null}
    </section>
  );
}

function PendingPaymentTools({ client, payment, ask }: { client: PayrollClient; payment: PayrollPayment; ask: (dialog: { title: string; label: string; action: string; optional?: boolean; hint?: string; save: (text: string) => Promise<unknown>; toast: string }) => void }) {
  return (
    <div className="payroll-row-tools">
      <button type="button" onClick={() => ask(payment.method === "Bank"
        ? { title: "تأكيد التحويل", label: "مرجع التحويل", action: "تم التحويل", optional: true, save: (reference) => client.confirm(payment.id, reference), toast: "أُكّد التحويل" }
        : { title: "إكمال الدفعة", label: "ملاحظة", action: "إكمال", optional: true, hint: "انقطع الاتصال أثناء الصرف. الإكمال يخصم الجرار مرة واحدة فقط.", save: () => client.pay({ key: payment.id, employeeId: payment.employeeId, amount: payment.amount, method: payment.method, kind: payment.kind }), toast: "اكتملت الدفعة" })}>{payment.method === "Bank" ? "تأكيد" : "إكمال"}</button>
      <button type="button" onClick={() => ask({ title: "إلغاء الدفعة", label: "السبب", action: "إلغاء الدفعة", save: (reason) => client.reverse(payment.id, reason), toast: "أُلغيت الدفعة" })}>إلغاء</button>
    </div>
  );
}

function PayTab({ session, client, can, data, done, openDocument }: Shared) {
  const [paying, setPaying] = useState<{ person: { id: string; name: string }; unpaid: number; kinds: PaymentKind[] } | null>(null);
  const [other, setOther] = useState("");
  const unpaid = data.people.filter((person) => person.unpaid > 0);
  const kinds: PaymentKind[] = [...(can.advances && data.settings.advances ? ["Advance" as const] : []), ...(can.pay ? ["Bonus" as const, "Overtime" as const] : [])];
  const others = data.people.filter((person) => person.active && person.id !== data.me);
  const person = others.find((entry) => entry.id === other);
  return (
    <>
      <StartNotice data={data} />
      <section className="daily-panel payroll-section">
        <header><h3>معتمد ينتظر الدفع</h3><b>{shekel(data.totals.unpaid)}</b></header>
        {unpaid.length ? (
          <ul className="payroll-rows">{unpaid.map((entry) => (
            <li key={entry.id} className="payroll-row">
              <div className="payroll-row-main"><span><strong>{entry.name}</strong><small>{rateText(entry.payType, entry.rate)}</small></span><b>{shekel(entry.unpaid)}</b></div>
              {can.pay ? <button type="button" className="daily-action" onClick={() => setPaying({ person: entry, unpaid: entry.unpaid, kinds: ["Wage"] })}><Banknote aria-hidden="true" />دفع</button> : null}
            </li>
          ))}</ul>
        ) : <p className="payroll-note">لا شيء معتمد ينتظر الدفع. اعتمد المستحق أولاً من «المستحقات الحالية».</p>}
        {unpaid.length && data.settings.bank && can.pay ? <ReportButtons session={session} name="كشف البنك" report={async () => payrollReport(data, (await client.jobs()).jobs)} /> : null}
      </section>
      {kinds.length ? (
        <section className="daily-panel payroll-section">
          <header><h3>صرف سلفة أو مكافأة</h3></header>
          <p className="payroll-note">تُصرف الآن مباشرة. السلفة تُخصم لاحقاً من قسائمه، والمكافأة لا تنقص من مستحقه.</p>
          <div className="payroll-inline">
            <label className="payroll-field">الموظف<select value={other} onChange={(event) => setOther(event.target.value)}><option value="">اختر الموظف</option>{others.map((entry) => <option key={entry.id} value={entry.id}>{entry.name}</option>)}</select></label>
            <button type="button" className="primary-button" disabled={!person} onClick={() => person && setPaying({ person, unpaid: 0, kinds })}><HandCoins aria-hidden="true" />صرف</button>
          </div>
        </section>
      ) : null}
      {paying ? <PayDialog client={client} employee={paying.person} unpaid={paying.unpaid} settings={data.settings} kinds={paying.kinds} onClose={() => setPaying(null)} onPaid={(payment, warning) => { setPaying(null); paid(payment, warning, done, openDocument); }} /> : null}
    </>
  );
}

type AccountDialog = { kind: "item" | "opening" | "leave" | "allowance" | "job" } | { kind: "plan" | "repay"; advance: PayrollAccount["advances"][number] } | { kind: "reason"; title: string; label: string; action: string; hint?: string; danger?: boolean; save: (text: string) => Promise<unknown>; toast: string } | { kind: "end"; id: string; name: string };

function AccountTab({ client, can, me, data, done, openDocument, employee, stamp, onEmployee }: Shared & { employee: string; stamp: number; onEmployee: (id: string) => void }) {
  const [account, setAccount] = useState<PayrollAccount | null>(null);
  const [failure, setFailure] = useState("");
  const [turn, setTurn] = useState(0);
  const [dialog, setDialog] = useState<AccountDialog | null>(null);
  const [endOn, setEndOn] = useState(data.today);
  useEffect(() => {
    setFailure("");
    if (!employee) { setAccount(null); return; }
    let live = true;
    client.account(employee).then((loaded) => { if (live) setAccount(loaded); }).catch((problem: unknown) => { if (live) setFailure(messageOf(problem)); });
    return () => { live = false; };
  }, [client, employee, stamp, turn]);
  const shown = account?.person.id === employee ? account : null;
  const who = shown ? { id: shown.person.id, name: shown.person.name } : null;
  const own = employee === me;
  const close = () => setDialog(null);
  const saved = (text: string) => { close(); done(text); };
  const button = (label: string, next: AccountDialog) => <button type="button" onClick={() => setDialog(next)}>{label}</button>;
  return (
    <>
      <label className="payroll-field payroll-picker">الموظف
        <select value={employee} onChange={(event) => onEmployee(event.target.value)}><option value="">اختر الموظف</option>{data.people.map((person) => <option key={person.id} value={person.id}>{person.name}</option>)}</select>
      </label>
      {!employee ? <p className="daily-empty">اختر موظفاً ليظهر كشف حسابه.</p> : <LoadState error={failure} loading={!shown} onRetry={() => setTurn(turn + 1)} />}
      {shown && who ? (
        <>
          <div className="payroll-hero">
            <div><small>غير معتمد حتى اليوم</small><b>{shekel(shown.person.draft.net)}</b></div>
            <div><small>معتمد غير مدفوع</small><b>{shekel(shown.person.unpaid)}</b></div>
            <div><small>سلف عليه</small><b>{shekel(shown.person.advances)}</b></div>
          </div>
          <p className="payroll-note">{rateText(shown.person.payType, shown.person.rate)}{shown.job.jobTitle ? ` · ${shown.job.jobTitle}` : ""}{shown.job.startDate ? ` · بدأ ${formatDate(shown.job.startDate)}` : ""}{shown.job.endDate ? ` · انتهى ${formatDate(shown.job.endDate)}` : ""}</p>
          {shown.person.problems.length ? <div className="payroll-problems"><strong>يحتاج مراجعة</strong><ul>{shown.person.problems.map((problem) => <li key={problem}>{problem}</li>)}</ul></div> : null}
          <div className="daily-setup-new payroll-actions">
            {can.prepare && !own ? <button type="button" className="ghost-button" onClick={() => setDialog({ kind: "item" })}>إضافة أو خصم</button> : null}
            {can.advances && !own && data.settings.advances ? <button type="button" className="ghost-button" onClick={() => setDialog({ kind: "opening" })}>سلفة سابقة</button> : null}
            {can.approve && !own && data.settings.leaves ? <button type="button" className="ghost-button" onClick={() => setDialog({ kind: "leave" })}>إجازة</button> : null}
            {can.approve && !own && data.settings.allowances ? <button type="button" className="ghost-button" onClick={() => setDialog({ kind: "allowance" })}>علاوة شهرية</button> : null}
            {can.settings ? <button type="button" className="ghost-button" onClick={() => setDialog({ kind: "job" })}>بيانات العمل</button> : null}
          </div>
          <PayrollAccountView account={shown} onDocument={openDocument} tools={{
            slip: (slip) => (can.approve && !own && slip.status === "Approved" && slip.paid <= 0
              ? button("إلغاء القسيمة", { kind: "reason", title: `إلغاء القسيمة ${slip.number}`, label: "السبب", action: "إلغاء القسيمة", danger: true, hint: "تبقى في السجل ملغاة، ويعود ما فيها غير معتمد ليُحسب من جديد.", save: (reason) => client.cancelSlip(slip.id, reason), toast: "أُلغيت القسيمة" }) : null),
            payment: (payment) => (can.pay && !own && payment.status === "Confirmed" && payment.kind !== "Repay"
              ? button("عكس الدفعة", { kind: "reason", title: `عكس الدفعة ${payment.number}`, label: "السبب", action: "عكس الدفعة", danger: true, hint: payment.method === "Cash" ? "يعود المبلغ إلى الجرار، ويبقى أصل الدفعة وسندها في السجل." : "يُسجَّل أن التحويل أُعيد، ويبقى أصل الدفعة وسندها في السجل.", save: async (reason) => client.reverse(payment.id, reason), toast: "عُكست الدفعة" }) : null),
            item: (item) => (can.approve && !own ? button("إلغاء البند", { kind: "reason", title: "إلغاء البند", label: "السبب", action: "إلغاء البند", danger: true, save: (reason) => client.decideItem(item.id, false, reason), toast: "أُلغي البند" }) : null),
            advance: (advance) => (can.advances && !own ? <>{button("خطة السداد", { kind: "plan", advance })}{button("سداد باليد", { kind: "repay", advance })}</> : null),
            allowance: (entry) => (can.approve && !own && !entry.to ? button("إنهاء", { kind: "end", id: entry.id, name: entry.label }) : null),
            leave: (leave) => (can.approve && !own ? button("إلغاء", { kind: "reason", title: "إلغاء الإجازة", label: "السبب", action: "إلغاء الإجازة", danger: true, save: () => client.cancelLeave(leave.id), toast: "أُلغيت الإجازة" }) : null),
          }} />
          {dialog?.kind === "item" ? <ItemDialog client={client} employee={who} today={data.today} direct={can.approve} onClose={close} onSaved={(status) => saved(status === "Approved" ? "أُضيف البند" : "أُرسل البند للاعتماد")} /> : null}
          {dialog?.kind === "opening" ? <AdvanceDialog client={client} employee={who} mode="opening" onClose={close} onSaved={saved} /> : null}
          {dialog?.kind === "plan" || dialog?.kind === "repay" ? <AdvanceDialog client={client} employee={who} mode={dialog.kind} advance={dialog.advance} onClose={close} onSaved={saved} /> : null}
          {dialog?.kind === "leave" ? <LeaveDialog client={client} employee={who} today={data.today} onClose={close} onSaved={saved} /> : null}
          {dialog?.kind === "allowance" ? <AllowanceDialog client={client} employee={who} today={data.today} onClose={close} onSaved={saved} /> : null}
          {dialog?.kind === "job" ? <JobDialog client={client} employee={who} job={shown.job} onClose={close} onSaved={saved} /> : null}
          {dialog?.kind === "reason" ? <ReasonDialog title={dialog.title} label={dialog.label} action={dialog.action} hint={dialog.hint} danger={dialog.danger} onClose={close} onSave={async (text) => { const result = await dialog.save(text) as { warning?: string | null } | undefined; close(); done(dialog.toast, result?.warning ?? undefined); }} /> : null}
          {dialog?.kind === "end" ? (
            <ConfirmEnd name={dialog.name} day={endOn} onDay={setEndOn} onClose={close} onSave={async () => { await client.endAllowance(dialog.id, endOn); saved("انتهت العلاوة"); }} />
          ) : null}
        </>
      ) : null}
    </>
  );
}

function ConfirmEnd({ name, day, onDay, onSave, onClose }: { name: string; day: string; onDay: (day: string) => void; onSave: () => Promise<void>; onClose: () => void }) {
  const { saving, error, run } = useSaving();
  return (
    <Dialog title={`إنهاء ${name}`} onCancel={onClose}>
      <form onSubmit={(event) => { event.preventDefault(); void run(onSave); }}>
        <label className="payroll-field">آخر يوم تُحسب فيه<DateInput aria-label="آخر يوم" value={day} onChange={(event) => onDay(event.target.value)} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <DialogActions saving={saving} label="حفظ" onCancel={onClose} />
      </form>
    </Dialog>
  );
}

const ACK_FILTERS = ["Pending", "Signed", "Paper", "Declined", "Objection"] as const;

/** «القسائم والتوقيعات»: كل مستند صدر. الفرع والمعتمد وحالة الدفع تُصفّى مما قُرئ، والباقي في الخادم. */
function ArchiveTab({ session, client, data, openDocument, stamp }: Shared & { stamp: number }) {
  const [filter, setFilter] = useState<ArchiveFilter>({});
  const [branch, setBranch] = useState("");
  const [by, setBy] = useState("");
  const [state, setState] = useState("");
  const [archive, setArchive] = useState<{ timeZone: string; rows: ArchiveRow[] } | null>(null);
  const [error, setError] = useState("");
  const [turn, setTurn] = useState(0);
  const key = JSON.stringify(filter);
  useEffect(() => {
    let live = true;
    setError("");
    const timer = window.setTimeout(() => {
      client.archive(JSON.parse(key) as ArchiveFilter).then((loaded) => { if (live) setArchive(loaded); }).catch((failure: unknown) => { if (live) setError(messageOf(failure)); });
    }, 250);
    return () => { live = false; window.clearTimeout(timer); };
  }, [client, key, stamp, turn]);
  const all = archive?.rows ?? [];
  const names = (pick: (row: ArchiveRow) => string | null) => [...new Set(all.map(pick).filter((value): value is string => !!value))].sort((left, right) => left.localeCompare(right, "ar"));
  const rows = all.filter((row) => (!branch || row.branch === branch) && (!by || row.by === by) && (!state || archiveState(row).startsWith(state)));
  const set = (change: Partial<ArchiveFilter>) => setFilter((current) => ({ ...current, ...change }));
  const title = (row: ArchiveRow) => `${row.kind === "Slip" ? "قسيمة" : "سند"} ${row.number}`;
  return (
    <>
      <FloatingFilters
        className="daily-filters"
        active={!!(filter.from || filter.to || filter.kind || filter.number || branch || by || state)}
        summary={filter.kind === "Slip" ? "القسائم" : filter.kind === "Receipt" ? "سندات الاستلام" : "كل المستندات"}
        resetKey={`${key}|${branch}|${by}|${state}`}
        main={<>
          <label><span>الموظف</span><select aria-label="الموظف" value={filter.employee ?? ""} onChange={(event) => set({ employee: event.target.value })}><option value="">كل الموظفين</option>{data.people.map((person) => <option key={person.id} value={person.id}>{person.name}</option>)}</select></label>
          <label><span>التوقيع</span><select aria-label="التوقيع" value={filter.ack ?? ""} onChange={(event) => set({ ack: event.target.value })}><option value="">الكل</option>{ACK_FILTERS.map((ack) => <option key={ack} value={ack}>{ACK_TEXT[ack]}</option>)}</select></label>
        </>}
      >
        <label><span>النوع</span><select aria-label="النوع" value={filter.kind ?? ""} onChange={(event) => set({ kind: event.target.value })}><option value="">الكل</option><option value="Slip">قسيمة</option><option value="Receipt">سند استلام</option></select></label>
        <label><span>من</span><DateInput aria-label="من تاريخ" value={filter.from ?? ""} max={data.today} onChange={(event) => set({ from: event.target.value })} /></label>
        <label><span>إلى</span><DateInput aria-label="إلى تاريخ" value={filter.to ?? ""} max={data.today} onChange={(event) => set({ to: event.target.value })} /></label>
        <label><span>الرقم</span><input type="search" aria-label="رقم المستند" inputMode="numeric" value={filter.number ?? ""} onChange={(event) => set({ number: event.target.value.replace(/\D/g, "").slice(0, 9) })} /></label>
        <label><span>حالة الدفع</span><select aria-label="حالة الدفع" value={state} onChange={(event) => setState(event.target.value)}><option value="">الكل</option><option value="معتمدة غير مدفوعة">غير مدفوعة</option><option value="مدفوع منها">مدفوعة جزئياً</option><option value="مدفوعة">مدفوعة</option><option value="معكوسة">معكوسة</option><option value="ملغاة">ملغاة</option></select></label>
        <label><span>الفرع</span><select aria-label="الفرع" value={branch} onChange={(event) => setBranch(event.target.value)}><option value="">كل الفروع</option>{names((row) => row.branch).map((name) => <option key={name}>{name}</option>)}</select></label>
        <label><span>من أصدرها</span><select aria-label="من أصدرها" value={by} onChange={(event) => setBy(event.target.value)}><option value="">الكل</option>{names((row) => row.by).map((name) => <option key={name}>{name}</option>)}</select></label>
      </FloatingFilters>
      <LoadState error={error} loading={!archive} onRetry={() => setTurn(turn + 1)} />
      {archive && !rows.length ? <p className="daily-empty">لا مستندات بهذا الاختيار.</p> : null}
      {archive && rows.length ? (
        <>
          <div className="daily-panel"><ul className="payroll-rows">
            {rows.map((row) => (
              <li key={row.id} className="payroll-row">
                <button type="button" className="payroll-row-main" onClick={() => openDocument(row.id)}>
                  <span>
                    <strong>{title(row)} · {row.employeeName} <span className={`daily-state ${row.ack === "Signed" || row.ack === "Paper" ? "is-done" : row.ack === "Declined" || row.ack === "Objection" ? "is-late" : row.ack === "Pending" ? "is-unable" : ""}`}>{archiveState(row)}</span></strong>
                    <small>{row.kind === "Slip" && row.from && row.to ? periodText(row.from, row.to) : `${PAYMENT_TEXT[row.paymentKind ?? "Wage"]} · ${METHOD_TEXT[row.method ?? "Cash"]}`} · {stampIn(row.at, archive.timeZone)} · {row.by}{row.branch ? ` · ${row.branch}` : ""}</small>
                  </span>
                  <b>{shekel(row.amount)}</b>
                </button>
              </li>
            ))}
          </ul></div>
          <div className="daily-setup-new"><ReportButtons session={session} report={() => ({
            title: "القسائم والتوقيعات", meta: [`عدد المستندات: ${rows.length}`], headers: ["المستند", "الموظف", "الفترة أو النوع", "المبلغ", "التاريخ", "أصدرها", "الفرع", "الحالة"],
            rows: rows.map((row) => [title(row), row.employeeName, row.kind === "Slip" && row.from && row.to ? periodText(row.from, row.to) : PAYMENT_TEXT[row.paymentKind ?? "Wage"], String(row.amount), formatDate(dayIn(row.at, archive.timeZone)), row.by, row.branch ?? "", archiveState(row)]),
          })} /></div>
        </>
      ) : null}
    </>
  );
}

type Flag = { [Key in keyof PayrollSettings]: PayrollSettings[Key] extends boolean ? Key : never }[keyof PayrollSettings];
const FLAGS: { key: Flag; label: string; hint: string }[] = [
  { key: "partialPay", label: "الدفع الجزئي", hint: "دفع جزء من المعتمد، والباقي يبقى له." },
  { key: "bank", label: "الدفع البنكي", hint: "مع مرجع التحويل وكشف للبنك." },
  { key: "passkey", label: "توقيع الاستلام بالبصمة", hint: "يوقّع الموظف السند ببصمة هاتفه. الدفع لا يتوقف عليه." },
  { key: "employeeAccount", label: "شاشة «مستحقاتي» للموظف", hint: "يرى كل موظف حسابه وحده." },
  { key: "advances", label: "السلف", hint: "صرفها وخصمها من القسائم." },
  { key: "allowances", label: "العلاوات الشهرية", hint: "مبلغ ثابت يُضاف للراتب." },
  { key: "leaves", label: "الإجازات", hint: "مدفوعة وغير مدفوعة." },
  { key: "overtime", label: "العمل الإضافي التلقائي", hint: "لمن أجره بالساعة، بعد عدد ساعات في اليوم." },
];

function SettingsTab({ client, can, data, done }: Shared) {
  const [form, setForm] = useState(data.settings);
  const [hours, setHours] = useState(String(data.settings.overtimeAfterHours));
  const [factor, setFactor] = useState(String(data.settings.overtimeFactor));
  const [log, setLog] = useState<Awaited<ReturnType<PayrollClient["log"]>> | null>(null);
  const { saving, error, run } = useSaving();
  const next: PayrollSettings = { ...form, overtimeAfterHours: Number(hours) || 0, overtimeFactor: Number(factor) || 0 };
  const changed = JSON.stringify(next) !== JSON.stringify(data.settings);
  const disabled = !can.settings;
  return (
    <>
      <section className="daily-panel payroll-section">
        <header><h3>البداية والاحتساب</h3></header>
        <div className="payroll-inline">
          <label className="payroll-field">تاريخ البداية<DateInput aria-label="تاريخ البداية" disabled={disabled} value={form.startDate ?? ""} onChange={(event) => setForm({ ...form, startDate: event.target.value || null })} /><small>لا يُحسب دوام قبله، ولا يتغير بعد أول قسيمة.</small></label>
          <label className="payroll-field">أيام الشهر للراتب الشهري<select disabled={disabled} value={form.monthBasis} onChange={(event) => setForm({ ...form, monthBasis: event.target.value as PayrollSettings["monthBasis"] })}><option value="Calendar">أيام الشهر الفعلية</option><option value="Thirty">30 يوماً لكل شهر</option></select></label>
        </div>
      </section>
      <section className="daily-panel payroll-section">
        <header><h3>الخيارات</h3></header>
        <div className="payroll-flags">
          {FLAGS.map((flag) => <label key={flag.key}><input type="checkbox" disabled={disabled} checked={form[flag.key]} onChange={(event) => setForm({ ...form, [flag.key]: event.target.checked })} /><span><strong>{flag.label}</strong><small>{flag.hint}</small></span></label>)}
        </div>
        {form.overtime ? <div className="payroll-inline"><AmountField label="بعد كم ساعة في اليوم؟" value={hours} onChange={setHours} /><AmountField label="تُحسب الساعة بـ (مثل 1.5)" value={factor} onChange={setFactor} /></div> : null}
        <p className="payroll-note">التأخير والغياب لا يُخصمان تلقائياً. يضيفهما المسؤول من «الحساب المالي للموظف» مع السبب.</p>
      </section>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {disabled ? <p className="payroll-note">تعديل الإعدادات لمن له صلاحية «إعدادات الرواتب».</p> : changed ? (
        <div className="daily-save"><small>تغييرات لم تُحفظ.</small><button type="button" className="primary-button" disabled={saving} onClick={() => void run(async () => { await client.saveSettings(next); done("حُفظت الإعدادات"); })}>{saving ? "جارٍ الحفظ…" : "حفظ"}</button><button type="button" className="ghost-button" onClick={() => { setForm(data.settings); setHours(String(data.settings.overtimeAfterHours)); setFactor(String(data.settings.overtimeFactor)); }}>تراجع</button></div>
      ) : null}
      {can.audit ? (
        <section className="daily-panel payroll-section">
          <header><h3>سجل الحركات</h3>{!log ? <button type="button" className="ghost-button" disabled={saving} onClick={() => void run(async () => setLog(await client.log()))}>عرض</button> : null}</header>
          {log ? <ul className="payroll-rows">{log.rows.map((entry) => <li key={entry.id} className="payroll-row"><div className="payroll-row-main"><span><strong>{LOG_TEXT[entry.action] ?? entry.action}{entry.employeeName ? `: ${entry.employeeName}` : ""}</strong><small>{stampIn(entry.at, log.timeZone)} · {entry.by}</small></span></div></li>)}</ul> : null}
          {log && log.rows.length % 200 === 0 && log.rows.length ? <button type="button" className="ghost-button" disabled={saving} onClick={() => void run(async () => { const more = await client.log(log.rows[log.rows.length - 1].id); setLog({ ...log, rows: [...log.rows, ...more.rows] }); })}>الأقدم</button> : null}
        </section>
      ) : null}
    </>
  );
}
