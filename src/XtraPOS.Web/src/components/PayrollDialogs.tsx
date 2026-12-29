import { useEffect, useRef, useState, type ReactNode } from "react";
import type { AllowanceType, AllowanceUnit, LeaveBalance, LeaveType, LegacyRow, PayrollAccount, PayrollClient, PayrollPayment, PayrollPerson, PayrollSettings, PaymentKind, StaffJob } from "../api/payroll";
import { isPhoneUi } from "../centralHost/mobile";
import { formatDate } from "../dateFormat";
import { ALLOWANCE_UNITS, ITEM_KINDS, money, PAYMENT_TEXT, periodText, rateText, shekel, signedMoney } from "../payroll/payrollRules";
import { Dialog, useSaving } from "./AttendanceDialogs";
import { cleanAmount, newRequestId } from "./CashTransferDialogs";
import { DateInput } from "./DateInput";
import { PosNumberPad } from "./PosNumberPad";
import { Waiting } from "./Waiting";
import "./payroll.css";

/** مبلغ واحد بلوحة الأرقام المشتركة على الكمبيوتر والتابلت، وبلوحة الهاتف نفسه على الموبايل. */
export function AmountField({ label, value, onChange, pad = false, hint }: { label: string; value: string; onChange: (value: string) => void; pad?: boolean; hint?: string }) {
  const typed = useRef(false);
  function press(key: string) {
    if (key === "Del") onChange("");
    else if (key === "BS") onChange(value.slice(0, -1));
    else if (/^[\d.]$/.test(key)) onChange(cleanAmount((typed.current ? value : "") + key));
    typed.current = true;
  }
  return (
    <div className="payroll-amount-field">
      <label className="payroll-field">{label}
        <input inputMode="decimal" dir="ltr" autoComplete="off" value={value} onChange={(event) => { typed.current = true; onChange(cleanAmount(event.target.value)); }} />
        {hint ? <small>{hint}</small> : null}
      </label>
      {pad && !isPhoneUi() ? <div className="payroll-pad"><PosNumberPad onKey={press} /></div> : null}
    </div>
  );
}

export function DialogActions({ saving, label, danger, onCancel }: { saving: boolean; label: string; danger?: boolean; onCancel: () => void }) {
  return (
    <div className="attendance-dialog-actions">
      <button type="submit" className={danger ? "primary-button is-danger" : "primary-button"} disabled={saving}>{saving ? "جارٍ الحفظ…" : label}</button>
      <button type="button" className="ghost-button" onClick={onCancel}>رجوع</button>
    </div>
  );
}

/** عملية تحتاج سبباً أو ملاحظة واحدة (عكس، إلغاء، رفض، رد). */
export function ReasonDialog({ title, label, hint, action, danger, optional, onSave, onClose }: {
  title: string; label: string; hint?: ReactNode; action: string; danger?: boolean; optional?: boolean; onSave: (text: string) => Promise<unknown>; onClose: () => void;
}) {
  const [note, setNote] = useState("");
  const { saving, error, setError, run } = useSaving();
  return (
    <Dialog title={title} onCancel={onClose}>
      <form onSubmit={(event) => { event.preventDefault(); if (!optional && !note.trim()) { setError(`اكتب ${label}.`); return; } void run(() => onSave(note.trim())); }}>
        {hint ? <p>{hint}</p> : null}
        <label className="payroll-field">{label}<textarea rows={3} maxLength={300} autoFocus value={note} onChange={(event) => setNote(event.target.value)} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <DialogActions saving={saving} label={action} danger={danger} onCancel={onClose} />
      </form>
    </Dialog>
  );
}

/** «تفاصيل المستحق»: كيف وصل الرقم، وتعديل ما يُخصم في هذه القسيمة، ثم الاعتماد أو الاعتماد والدفع. */
export function DraftDialog({ client, person, through, me, canApprove, canPay, onApproved, onClose }: {
  client: PayrollClient;
  person: PayrollPerson;
  through: string;
  me: string;
  canApprove: boolean;
  canPay: boolean;
  /** pay: يفتح نافذة الدفع بعد الاعتماد، وهما حدثان منفصلان. */
  onApproved: (number: number, pay: boolean) => void;
  onClose: () => void;
}) {
  const [draft, setDraft] = useState(person.draft);
  const [problems, setProblems] = useState(person.problems);
  const [chosen, setChosen] = useState<Record<string, string>>({});
  const [stale, setStale] = useState(false);
  const key = useRef(newRequestId());
  const { saving, error, run } = useSaving();
  const amounts = (values: Record<string, string>) => Object.fromEntries(Object.entries(values).map(([id, value]) => [id, Number(value) || 0]));

  // بعد التعديل يُعاد الحساب في الخادم، ولا يُعتمد رقم لم يُعرض.
  useEffect(() => {
    if (!stale) return;
    let live = true;
    const timer = window.setTimeout(() => void run(async () => {
      const next = await client.preview(person.id, through, amounts(chosen));
      if (!live) return;
      setDraft(next.person.draft);
      setProblems(next.person.problems);
      setStale(false);
    }), 450);
    return () => { live = false; window.clearTimeout(timer); };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [stale, chosen]);

  const approve = (pay: boolean) => run(async () => {
    const slip = await client.approve({ key: key.current, employeeId: person.id, through, net: draft.net, chosen: amounts(chosen) });
    onApproved(slip.number, pay);
  });
  const own = person.id === me;
  const excuse = (date: string) => run(async () => { await client.excuse(person.id, date, ""); setStale(true); });
  return (
    <Dialog title={`مستحق ${person.name}`} onCancel={onClose}>
      <div className="payroll-document">
        <p className="payroll-note">{periodText(draft.from, draft.to)} · {rateText(person.payType, person.rate)}{draft.hours ? ` · ${money(draft.hours)} ساعة` : ""}</p>
        {problems.length ? (
          <div className="payroll-problems" role="note"><strong>يحتاج مراجعة</strong><ul>{problems.map((problem) => <li key={problem}>{problem}</li>)}</ul></div>
        ) : null}
        <ul className="payroll-lines">
          {draft.lines.map((line, index) => {
            const editable = canApprove && !own && line.sourceId !== null && line.open !== null && line.amount <= 0;
            return (
              <li key={line.sourceId ?? `${line.kind}-${index}`} className={line.amount < 0 ? "is-minus" : undefined}>
                <span>{line.label}
                  {line.quantity != null && line.rate != null && line.quantity !== 1 && !line.date ? <small>{Math.round(line.quantity * 100) / 100} × {money(line.rate)}</small> : null}
                  {editable ? <small>الباقي عليه {money(line.open!)}</small> : null}
                </span>
                {editable ? (
                  <input inputMode="decimal" dir="ltr" aria-label={`يُخصم الآن من: ${line.label}`} value={chosen[line.sourceId!] ?? String(Math.abs(line.amount))}
                    onChange={(event) => { const value = cleanAmount(event.target.value); setChosen({ ...chosen, [line.sourceId!]: value }); setStale(true); }} />
                ) : line.date && canApprove && !own ? (
                  <span className="payroll-cut"><button type="button" className="ghost-button" disabled={saving || stale} onClick={() => void excuse(line.date!)}>قبول العذر</button><b>{signedMoney(line.amount)}</b></span>
                ) : <b>{signedMoney(line.amount)}</b>}
              </li>
            );
          })}
        </ul>
        <dl className="payroll-totals">
          <div><dt>الإجمالي</dt><dd>{shekel(draft.gross)}</dd></div>
          <div><dt>الخصميات والسلف</dt><dd>{shekel(draft.deductions)}</dd></div>
          <div className="is-main"><dt>الصافي</dt><dd>{shekel(draft.net)}</dd></div>
          {person.unpaid > 0 ? <div><dt>ومعتمد سابق غير مدفوع</dt><dd>{shekel(person.unpaid)}</dd></div> : null}
        </dl>
        {own && canApprove ? <p className="payroll-note">هذا مستحقك أنت، فيعتمده مسؤول آخر.</p> : null}
        {canApprove && !own && draft.ready && !draft.due ? <p className="payroll-note">فترته لم تكتمل بعد. اعتماده الآن يصرف ما تراكم حتى هذا اليوم، والباقي في قسيمة لاحقة.</p> : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="attendance-dialog-actions">
          {canApprove && !own && draft.ready ? (
            <>
              {canPay && draft.net + person.unpaid > 0 ? <button type="button" className="primary-button" disabled={saving || stale} onClick={() => void approve(true)}>اعتماد ودفع</button> : null}
              <button type="button" className={canPay ? "ghost-button" : "primary-button"} disabled={saving || stale} onClick={() => void approve(false)}>{saving ? "لحظة…" : "اعتماد"}</button>
            </>
          ) : null}
          <button type="button" className="ghost-button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </Dialog>
  );
}

/** دفع مستحق معتمد، أو صرف سلفة أو مكافأة. مفتاح الطلب ثابت ما بقيت النافذة، فإعادة المحاولة لا تدفع مرتين. */
export function PayDialog({ client, employee, unpaid, settings, kinds, onPaid, onClose }: {
  client: PayrollClient;
  employee: { id: string; name: string };
  unpaid: number;
  settings: PayrollSettings;
  kinds: PaymentKind[];
  onPaid: (payment: PayrollPayment, warning: string | null) => void;
  onClose: () => void;
}) {
  const [kind, setKind] = useState<PaymentKind>(kinds[0]);
  const [amount, setAmount] = useState(kinds[0] === "Wage" ? String(unpaid) : "");
  const [method, setMethod] = useState<"Cash" | "Bank">("Cash");
  const [reference, setReference] = useState("");
  const [transferred, setTransferred] = useState(true);
  const [installment, setInstallment] = useState("");
  const [note, setNote] = useState("");
  const { saving, error, setError, run } = useSaving();
  // مفتاح جديد كلما تغيّر محتوى الطلب، والمفتاح نفسه لإعادة المحتوى نفسه.
  const sent = useRef({ key: newRequestId(), body: "" });
  const value = Number(amount);
  const left = Math.round((unpaid - value) * 100) / 100;

  function submit() {
    if (!(value > 0)) { setError("أدخل المبلغ."); return; }
    if (kind === "Wage" && left < 0) { setError(`المتبقي المعتمد ${money(unpaid)}، ولا يُدفع أكثر منه.`); return; }
    if (kind === "Wage" && !settings.partialPay && left !== 0) { setError("الدفع الجزئي غير مفعّل. ادفع المتبقي كاملاً."); return; }
    const body = { employeeId: employee.id, amount: value, method, kind, note: note.trim() || undefined, ...(method === "Bank" ? { reference: reference.trim() || undefined, transferred } : {}), ...(kind === "Advance" && Number(installment) > 0 ? { installment: Number(installment) } : {}) };
    const text = JSON.stringify(body);
    if (sent.current.body && sent.current.body !== text) sent.current.key = newRequestId();
    sent.current.body = text;
    void run(async () => {
      const result = await client.pay({ key: sent.current.key, ...body });
      onPaid(result.payment, result.warning);
    });
  }

  return (
    <Dialog title={kind === "Wage" ? `دفع مستحقات ${employee.name}` : `صرف ${PAYMENT_TEXT[kind]} إلى ${employee.name}`} onCancel={onClose}>
      <form onSubmit={(event) => { event.preventDefault(); submit(); }}>
        {kinds.length > 1 ? (
          <div className="payroll-choice" role="group" aria-label="نوع الدفعة">{kinds.map((entry) => <button key={entry} type="button" aria-pressed={kind === entry} onClick={() => setKind(entry)}>{PAYMENT_TEXT[entry]}</button>)}</div>
        ) : null}
        {kind === "Wage" ? <p className="payroll-amount"><small>المتبقي المعتمد</small><b>{shekel(unpaid)}</b></p> : null}
        <AmountField label="المبلغ المدفوع الآن (₪)" value={amount} onChange={setAmount} pad hint={kind === "Wage" && value > 0 && left > 0 ? `يبقى له ${money(left)} ₪` : undefined} />
        {settings.bank ? (
          <div className="payroll-choice" role="group" aria-label="طريقة الدفع">
            <button type="button" aria-pressed={method === "Cash"} onClick={() => setMethod("Cash")}>نقداً من الجرار</button>
            <button type="button" aria-pressed={method === "Bank"} onClick={() => setMethod("Bank")}>تحويل بنكي</button>
          </div>
        ) : null}
        {method === "Cash" ? <p className="payroll-note">يُخصم المبلغ من جرار هذه النقطة، ولا يُسجَّل في «النفقات» مرة ثانية.</p> : (
          <>
            <label className="payroll-field">مرجع التحويل<input dir="ltr" maxLength={100} value={reference} onChange={(event) => setReference(event.target.value)} /></label>
            <label className="payroll-check"><input type="checkbox" checked={transferred} onChange={(event) => setTransferred(event.target.checked)} />تم التحويل فعلاً</label>
            {!transferred ? <p className="payroll-note">تبقى «بانتظار التأكيد» بلا سند استلام حتى تؤكدها.</p> : null}
          </>
        )}
        {kind === "Advance" ? <AmountField label="يُخصم من كل قسيمة (اختياري)" value={installment} onChange={setInstallment} hint="فارغ: تُخصم كاملة من أول قسيمة." /> : null}
        <label className="payroll-field">ملاحظة (اختياري)<input maxLength={300} value={note} onChange={(event) => setNote(event.target.value)} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <DialogActions saving={saving} label={value > 0 ? `دفع ${money(value)} ₪` : "دفع"} onCancel={onClose} />
      </form>
    </Dialog>
  );
}

export function ItemDialog({ client, employee, today, direct, onSaved, onClose }: { client: PayrollClient; employee: { id: string; name: string }; today: string; direct: boolean; onSaved: (status: string) => void; onClose: () => void }) {
  const [kind, setKind] = useState(ITEM_KINDS[0].kind);
  const [amount, setAmount] = useState("");
  const [date, setDate] = useState(today);
  const [note, setNote] = useState("");
  const key = useRef(newRequestId());
  const { saving, error, setError, run } = useSaving();
  const adds = ITEM_KINDS.find((entry) => entry.kind === kind)!.adds;
  return (
    <Dialog title={`إضافة أو خصم: ${employee.name}`} onCancel={onClose}>
      <form onSubmit={(event) => {
        event.preventDefault();
        if (!(Number(amount) > 0)) { setError("أدخل المبلغ."); return; }
        if (!adds && !note.trim()) { setError("اكتب سبب الخصم."); return; }
        void run(async () => onSaved((await client.addItem({ key: key.current, employeeId: employee.id, kind, amount: Number(amount), date: date || undefined, note: note.trim() || undefined })).status));
      }}>
        <label className="payroll-field">النوع
          <select value={kind} onChange={(event) => setKind(event.target.value)}>
            <optgroup label="يُضاف له">{ITEM_KINDS.filter((entry) => entry.adds).map((entry) => <option key={entry.kind} value={entry.kind}>{entry.label}</option>)}</optgroup>
            <optgroup label="يُخصم منه">{ITEM_KINDS.filter((entry) => !entry.adds).map((entry) => <option key={entry.kind} value={entry.kind}>{entry.label}</option>)}</optgroup>
          </select>
        </label>
        <AmountField label={adds ? "المبلغ المضاف (₪)" : "المبلغ المخصوم (₪)"} value={amount} onChange={setAmount} />
        <label className="payroll-field">التاريخ<DateInput aria-label="التاريخ" value={date} onChange={(event) => setDate(event.target.value)} /></label>
        <label className="payroll-field">{adds ? "السبب (اختياري)" : "السبب"}<input maxLength={300} value={note} onChange={(event) => setNote(event.target.value)} /></label>
        <p className="payroll-note">{direct ? "يدخل في قسيمته القادمة." : "يُرسل لمن يعتمد، ثم يدخل في قسيمته القادمة."}</p>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <DialogActions saving={saving} label="حفظ" onCancel={onClose} />
      </form>
    </Dialog>
  );
}

/** سلفة أُعطيت قبل بدء الرواتب، وتعديل خطة سداد سلفة، وسدادها باليد. */
export function AdvanceDialog({ client, employee, advance, mode, onSaved, onClose }: {
  client: PayrollClient; employee: { id: string; name: string }; advance?: PayrollAccount["advances"][number]; mode: "opening" | "plan" | "repay"; onSaved: (text: string) => void; onClose: () => void;
}) {
  const [amount, setAmount] = useState(mode === "repay" && advance ? String(advance.remaining) : "");
  const [installment, setInstallment] = useState(advance?.installment ? String(advance.installment) : "");
  const [from, setFrom] = useState(advance?.repayFrom ?? "");
  const [note, setNote] = useState("");
  const key = useRef(newRequestId());
  const { saving, error, setError, run } = useSaving();
  const part = Number(installment) > 0 ? Number(installment) : null;
  function submit() {
    if (mode !== "plan" && !(Number(amount) > 0)) { setError("أدخل المبلغ."); return; }
    void run(async () => {
      if (mode === "opening") await client.openingAdvance({ key: key.current, employeeId: employee.id, amount: Number(amount), installment: part ?? undefined, note: note.trim() || undefined });
      else if (mode === "plan") await client.planAdvance(advance!.id, { installment: part, repayFrom: from });
      else await client.repayAdvance(advance!.id, { key: key.current, amount: Number(amount), note: note.trim() || undefined });
      onSaved(mode === "repay" ? "سُجّل السداد" : "حُفظت السلفة");
    });
  }
  return (
    <Dialog title={mode === "opening" ? `سلفة سابقة على ${employee.name}` : mode === "plan" ? "خطة سداد السلفة" : "سداد سلفة باليد"} onCancel={onClose}>
      <form onSubmit={(event) => { event.preventDefault(); submit(); }}>
        {mode === "opening" ? <p>للباقي من سلفة أُعطيت قبل بدء الرواتب. لا يخرج شيء من الجرار الآن.</p> : null}
        {mode === "repay" ? <p>الباقي عليها {money(advance?.remaining ?? 0)} ₪. هذا التسجيل يُنقص السلفة فقط ولا يُدخل النقد في الجرار، فأدخله بحركة مستقلة.</p> : null}
        {mode !== "plan" ? <AmountField label="المبلغ (₪)" value={amount} onChange={setAmount} /> : null}
        {mode !== "repay" ? <AmountField label="يُخصم من كل قسيمة (اختياري)" value={installment} onChange={setInstallment} hint="فارغ: كامل الباقي من أول قسيمة." /> : null}
        {mode === "plan" ? <label className="payroll-field">يبدأ الخصم من<DateInput aria-label="يبدأ الخصم من" value={from} onChange={(event) => setFrom(event.target.value)} /></label> : null}
        {mode !== "plan" ? <label className="payroll-field">ملاحظة (اختياري)<input maxLength={300} value={note} onChange={(event) => setNote(event.target.value)} /></label> : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <DialogActions saving={saving} label="حفظ" onCancel={onClose} />
      </form>
    </Dialog>
  );
}

export function LeaveDialog({ client, employee, today, types, balances, onSaved, onClose }: { client: PayrollClient; employee: { id: string; name: string }; today: string; types: LeaveType[]; balances: LeaveBalance[]; onSaved: (text: string) => void; onClose: () => void }) {
  const [label, setLabel] = useState(types[0]?.label ?? "");
  const paid = types.find((type) => type.label === label)?.paid ?? true;
  const balance = balances.find((entry) => entry.label === label);
  const [from, setFrom] = useState(today);
  const [to, setTo] = useState(today);
  const [hours, setHours] = useState("");
  const [note, setNote] = useState("");
  const { saving, error, run } = useSaving();
  return (
    <Dialog title={`إجازة ${employee.name}`} onCancel={onClose}>
      <form onSubmit={(event) => { event.preventDefault(); void run(async () => { await client.addLeave({ employeeId: employee.id, paid, label: label || undefined, from, to, hoursPerDay: Number(hours) > 0 ? Number(hours) : undefined, note: note.trim() || undefined }); onSaved("حُفظت الإجازة"); }); }}>
        <div className="payroll-choice" role="group" aria-label="نوع الإجازة">
          {types.map((type) => <button key={type.label} type="button" aria-pressed={type.label === label} onClick={() => setLabel(type.label)}>{type.label}</button>)}
        </div>
        <p className="payroll-note">{paid ? "مدفوعة" : "بلا راتب"}{balance ? ` · باقٍ له ${balance.left} من ${balance.days} يوم هذه السنة` : ""}</p>
        <label className="payroll-field">من<DateInput aria-label="من" value={from} onChange={(event) => setFrom(event.target.value)} /></label>
        <label className="payroll-field">إلى<DateInput aria-label="إلى" value={to} min={from} onChange={(event) => setTo(event.target.value)} /></label>
        {paid ? <AmountField label="ساعات كل يوم (لمن أجره بالساعة)" value={hours} onChange={setHours} /> : null}
        <label className="payroll-field">ملاحظة (اختياري)<input maxLength={300} value={note} onChange={(event) => setNote(event.target.value)} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <DialogActions saving={saving} label="حفظ" onCancel={onClose} />
      </form>
    </Dialog>
  );
}

export function AllowanceDialog({ client, employee, today, types, onSaved, onClose }: { client: PayrollClient; employee: { id: string; name: string }; today: string; types: AllowanceType[]; onSaved: (text: string) => void; onClose: () => void }) {
  const [label, setLabel] = useState("");
  const [amount, setAmount] = useState("");
  const [unit, setUnit] = useState<AllowanceUnit>("Fixed");
  const [from, setFrom] = useState(today);
  const { saving, error, setError, run } = useSaving();
  return (
    <Dialog title={`علاوة شهرية: ${employee.name}`} onCancel={onClose}>
      <form onSubmit={(event) => { event.preventDefault(); if (!label.trim() || !(Number(amount) > 0)) { setError("أدخل اسم العلاوة ومبلغها."); return; } void run(async () => { await client.addAllowance({ employeeId: employee.id, label: label.trim(), amount: Number(amount), unit, from }); onSaved("حُفظت العلاوة"); }); }}>
        {types.length ? <div className="payroll-choice" role="group" aria-label="اختر من القائمة">{types.map((type) => <button key={type.label} type="button" aria-pressed={type.label === label} onClick={() => { setLabel(type.label); setAmount(String(type.amount)); setUnit(type.unit ?? "Fixed"); }}>{type.label}</button>)}</div> : null}
        <label className="payroll-field">اسمها<input maxLength={100} autoFocus value={label} onChange={(event) => setLabel(event.target.value)} /></label>
        <AmountField label="القيمة" value={amount} onChange={setAmount} />
        <label className="payroll-field">طريقة الحساب<select value={unit} onChange={(event) => setUnit(event.target.value as AllowanceUnit)}>{ALLOWANCE_UNITS.map((entry) => <option key={entry.unit} value={entry.unit}>{entry.label}</option>)}</select></label>
        <label className="payroll-field">تسري من<DateInput aria-label="تسري من" value={from} onChange={(event) => setFrom(event.target.value)} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <DialogActions saving={saving} label="حفظ" onCancel={onClose} />
      </form>
    </Dialog>
  );
}

const JOB_FIELDS: { key: Exclude<keyof StaffJob, "leaveDays">; label: string; date?: boolean }[] = [
  { key: "startDate", label: "بداية العمل", date: true }, { key: "fixedDate", label: "التثبيت", date: true }, { key: "endDate", label: "نهاية العمل", date: true },
  { key: "jobTitle", label: "المسمى الوظيفي" }, { key: "bankName", label: "البنك" }, { key: "bankAccount", label: "رقم الحساب أو الآيبان" },
];

/** بيانات العمل الإضافية: كلها اختيارية. */
export function JobFields({ job, onChange }: { job: StaffJob; onChange: (job: StaffJob) => void }) {
  return (
    <div className="payroll-job">
      {JOB_FIELDS.map((field) => (
        <label key={field.key} className="payroll-field">{field.label}
          {field.date
            ? <DateInput aria-label={field.label} value={job[field.key] ?? ""} onChange={(event) => onChange({ ...job, [field.key]: event.target.value || null })} />
            : <input maxLength={field.key === "bankAccount" ? 60 : 100} dir={field.key === "bankAccount" ? "ltr" : undefined} value={job[field.key] ?? ""} onChange={(event) => onChange({ ...job, [field.key]: event.target.value || null })} />}
        </label>
      ))}
      <label className="payroll-field">أيام إجازته السنوية<input inputMode="numeric" dir="ltr" placeholder="حسب الإعدادات" value={job.leaveDays ?? ""} onChange={(event) => { const days = event.target.value.replace(/\D/g, "").slice(0, 3); onChange({ ...job, leaveDays: days === "" ? null : Number(days) }); }} /></label>
    </div>
  );
}

export function JobDialog({ client, employee, job: saved, onSaved, onClose }: { client: PayrollClient; employee: { id: string; name: string }; job: StaffJob; onSaved: (text: string) => void; onClose: () => void }) {
  const [job, setJob] = useState(saved);
  const { saving, error, run } = useSaving();
  return (
    <Dialog title={`بيانات عمل ${employee.name}`} onCancel={onClose}>
      <form onSubmit={(event) => { event.preventDefault(); void run(async () => { await client.saveJob(employee.id, job); onSaved("حُفظت بيانات العمل"); }); }}>
        <JobFields job={job} onChange={setJob} />
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <DialogActions saving={saving} label="حفظ" onCancel={onClose} />
      </form>
    </Dialog>
  );
}

const LEGACY_TEXT: Record<LegacyRow["kind"], string> = { Salary: "الرواتب المقيدة", Allowance: "العلاوات والساعات المقيدة", Advance: "السلف والأقساط", Errors: "أخطاء الجرار (مجموع كل شهر)" };

/** ما نُقل من النظام القديم: للاطلاع، ولا يدخل أي حساب هنا. */
export function LegacyDialog({ client, employee, onClose }: { client: PayrollClient; employee: { id: string; name: string }; onClose: () => void }) {
  const [rows, setRows] = useState<LegacyRow[] | null>(null);
  const { error, run } = useSaving();
  // eslint-disable-next-line react-hooks/exhaustive-deps
  useEffect(() => { void run(async () => setRows((await client.legacy(employee.id)).rows)); }, [client, employee.id]);
  return (
    <Dialog title={`${employee.name} في النظام القديم`} closable onCancel={onClose}>
      <div className="payroll-document">
        <p className="payroll-note">للاطلاع فقط. لا يدخل شيء منها في المستحقات الجديدة.</p>
        <LoadState error={error} loading={!rows} onRetry={() => void run(async () => setRows((await client.legacy(employee.id)).rows))} />
        {(["Salary", "Allowance", "Advance", "Errors"] as const).map((kind) => {
          const own = (rows ?? []).filter((row) => row.kind === kind);
          return own.length ? (
            <details key={kind} className="staff-pay-more" open={kind === "Salary"}><summary>{LEGACY_TEXT[kind]} ({own.length})</summary>
              <ul className="payroll-lines">{own.map((row) => (
                <li key={row.id}><span>{row.label}<small>{kind === "Salary" ? `أساسي ${money(row.basic ?? 0)} · إضافات ${money(row.additions ?? 0)} · خصم ${money(row.deductions ?? 0)}` : `${formatDate(row.date)}${row.endDate ? ` إلى ${formatDate(row.endDate)}` : ""}`}</small></span><b>{signedMoney(row.amount)}</b></li>
              ))}</ul>
            </details>
          ) : null;
        })}
      </div>
    </Dialog>
  );
}

/** تحميل بيانات شاشة: الخطأ مع «إعادة المحاولة»، والانتظار مكان المحتوى. */
export function LoadState({ error, loading, onRetry }: { error: string; loading: boolean; onRetry: () => void }) {
  if (error) return <div className="payroll-failed"><p className="form-error" role="alert">{error}</p><button type="button" className="ghost-button" onClick={onRetry}>إعادة المحاولة</button></div>;
  return loading ? <Waiting label="جاري التحميل…" /> : null;
}
