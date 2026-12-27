import { useEffect, useState } from "react";
import type { AllowanceUnit, PayrollClient, PayrollCurrent, PayrollSettings } from "../api/payroll";
import { ALLOWANCE_UNITS } from "../payroll/payrollRules";
import { useSaving } from "./AttendanceDialogs";
import { cleanAmount } from "./CashTransferDialogs";
import { DateInput } from "./DateInput";
import { AmountField } from "./PayrollDialogs";

type Of<Kind> = { [Key in keyof PayrollSettings]: PayrollSettings[Key] extends Kind ? Key : never }[keyof PayrollSettings];
type Flag = Of<boolean>;
type NumberKey = Of<number>;

const FLAGS: { key: Flag; label: string; hint: string }[] = [
  { key: "partialPay", label: "الدفع الجزئي", hint: "دفع جزء من المعتمد، والباقي يبقى له." },
  { key: "bank", label: "الدفع البنكي", hint: "مع مرجع التحويل وكشف للبنك." },
  { key: "passkey", label: "توقيع الاستلام بالبصمة", hint: "يوقّع الموظف السند ببصمة هاتفه. الدفع لا يتوقف عليه." },
  { key: "employeeAccount", label: "شاشة «مستحقاتي» للموظف", hint: "يرى كل موظف حسابه وحده." },
  { key: "advances", label: "السلف", hint: "صرفها وخصمها من القسائم." },
];
const PAY_TYPES = [{ type: "Monthly", label: "راتب شهري" }, { type: "Daily", label: "أجر يومي" }, { type: "Hourly", label: "أجر بالساعة" }];

/** الأرقام تبقى نصاً أثناء الكتابة. */
const NUMBERS: NumberKey[] = ["overtimeAfterHours", "overtimeFactor", "overtimeMinMinutes", "overtimeMaxHours", "restDays", "absenceFactor", "lateGrace", "lateFactor"];
const textsOf = (settings: PayrollSettings) => Object.fromEntries(NUMBERS.map((key) => [key, String(settings[key])])) as Record<NumberKey, string>;
interface AllowanceRow { label: string; amount: string; unit: AllowanceUnit }
interface LeaveRow { label: string; paid: boolean; days: string }
const allowanceRows = (settings: PayrollSettings): AllowanceRow[] => settings.allowanceTypes.map((type) => ({ label: type.label, amount: String(type.amount), unit: type.unit ?? "Fixed" }));
const leaveRows = (settings: PayrollSettings): LeaveRow[] => settings.leaveTypes.map((type) => ({ ...type, days: type.days == null ? "" : String(type.days) }));

function replace<Row>(rows: Row[], index: number, change: Partial<Row>) {
  return rows.map((row, at) => (at === index ? { ...row, ...change } : row));
}

/** «الإعدادات»: كل قاعدة بمفتاحها، وتفاصيلها تظهر عند تفعيلها فقط. */
export function PayrollSettingsForm({ client, data, disabled, onSaved }: { client: PayrollClient; data: PayrollCurrent; disabled: boolean; onSaved: () => void }) {
  const saved = data.settings;
  const [form, setForm] = useState(saved);
  const [texts, setTexts] = useState(() => textsOf(saved));
  const [allowances, setAllowances] = useState(() => allowanceRows(saved));
  const [leaves, setLeaves] = useState(() => leaveRows(saved));
  const [attendance, setAttendance] = useState<{ scheduled: boolean; dayOff: boolean } | null>(null);
  const { saving, error, run } = useSaving();
  useEffect(() => {
    let live = true;
    client.settings().then((read) => { if (live) setAttendance(read); }).catch(() => undefined);
    return () => { live = false; };
  }, [client]);

  const next: PayrollSettings = {
    ...form,
    ...Object.fromEntries(NUMBERS.map((key) => [key, Number(texts[key]) || 0])),
    allowanceTypes: allowances.map((row) => ({ label: row.label.trim(), amount: Number(row.amount) || 0, unit: row.unit })),
    leaveTypes: leaves.map((row) => ({ label: row.label.trim(), paid: row.paid, days: row.days === "" ? null : Number(row.days) })),
  };
  const changed = JSON.stringify(next) !== JSON.stringify({ ...saved, allowanceTypes: saved.allowanceTypes.map((type) => ({ label: type.label, amount: type.amount, unit: type.unit ?? "Fixed" })), leaveTypes: saved.leaveTypes.map((type) => ({ label: type.label, paid: type.paid, days: type.days })) });
  const reset = () => { setForm(saved); setTexts(textsOf(saved)); setAllowances(allowanceRows(saved)); setLeaves(leaveRows(saved)); };
  const flag = (key: Flag, label: string, hint: string) => (
    <label key={key}><input type="checkbox" disabled={disabled} checked={form[key]} onChange={(event) => setForm({ ...form, [key]: event.target.checked })} /><span><strong>{label}</strong><small>{hint}</small></span></label>
  );
  const number = (key: NumberKey, label: string, hint?: string) => <AmountField label={label} hint={hint} value={texts[key]} onChange={(value) => { if (!disabled) setTexts({ ...texts, [key]: value }); }} />;
  const toggle = (list: string[], value: string, on: boolean) => (on ? [...list, value] : list.filter((entry) => entry !== value));
  const cuts = form.absenceCut || form.lateCut;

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
        <header><h3>الغياب والتأخير</h3></header>
        <div className="payroll-flags">
          {flag("absenceCut", "خصم الغياب", "لصاحب الراتب الشهري. اليومي والساعة لا يُدفع لهما يوم لم يداوماه أصلاً.")}
          {flag("lateCut", "خصم التأخير", "للشهري واليومي. من أجره بالساعة يُدفع له ما داومه فقط.")}
        </div>
        {form.absenceCut ? (
          <div className="payroll-inline">
            {number("restDays", "أيام الراحة في الأسبوع", attendance?.dayOff ? "العطلة محددة في «إعدادات الدوام»، فهي المعتمدة." : "لا يُخصم عنها. الأسبوع من السبت.")}
            {number("absenceFactor", "كم يوماً يُخصم عن يوم الغياب؟")}
          </div>
        ) : null}
        {form.lateCut ? (
          <>
            <div className="payroll-inline">
              {number("lateGrace", "دقائق السماح")}
              <label className="payroll-field">بعد السماح<select disabled={disabled} value={form.lateWhole ? "whole" : "over"} onChange={(event) => setForm({ ...form, lateWhole: event.target.value === "whole" })}><option value="whole">يُخصم التأخير كله</option><option value="over">يُخصم ما زاد عن السماح فقط</option></select></label>
              {number("lateFactor", "دقيقة التأخير تُخصم بـ (مثل 1)")}
            </div>
            {attendance && !attendance.scheduled ? <p className="payroll-problems" role="note">لا يوجد وقت بداية للدوام، فلن يُحسب تأخير لأحد. حدده من «دوامي» ← «إعدادات الدوام» ← «تحديد وقت بداية الدوام ونهايته»، للكل أو لكل فرع أو موظف.</p> : null}
          </>
        ) : null}
        {cuts ? (
          <details className="staff-pay-more"><summary>موظفون لا يُخصم عليهم غياب ولا تأخير{form.exempt.length ? ` (${form.exempt.length})` : ""}</summary>
            <div className="payroll-flags">{data.people.map((person) => <label key={person.id}><input type="checkbox" disabled={disabled} checked={form.exempt.includes(person.id)} onChange={(event) => setForm({ ...form, exempt: toggle(form.exempt, person.id, event.target.checked) })} /><span><strong>{person.name}</strong></span></label>)}</div>
          </details>
        ) : null}
        <p className="payroll-note">كل خصم يظهر بيومه في المستحق قبل الاعتماد، ومعه زر «قبول العذر». من لم يسجل أي دوام طوال الشهر لا يُخصم عليه، بل يظهر تنبيه.</p>
      </section>

      <section className="daily-panel payroll-section">
        <header><h3>العمل الإضافي</h3></header>
        <div className="payroll-flags">{flag("overtime", "احتساب العمل الإضافي", "يُضاف وحده من ساعات الدوام.")}</div>
        {form.overtime ? (
          <>
            <div className="payroll-inline">
              {number("overtimeAfterHours", "بعد كم ساعة في اليوم؟")}
              {number("overtimeFactor", "تُحسب الساعة بـ (مثل 1.5)")}
              {number("overtimeMinMinutes", "أقل مدة تُحسب (دقائق)")}
              {number("overtimeMaxHours", "أقصى ساعات إضافية في اليوم", "صفر = بلا حد.")}
            </div>
            <div className="payroll-flags" role="group" aria-label="لمن يُحسب العمل الإضافي">{PAY_TYPES.map((entry) => <label key={entry.type}><input type="checkbox" disabled={disabled} checked={form.overtimeTypes.includes(entry.type)} onChange={(event) => setForm({ ...form, overtimeTypes: toggle(form.overtimeTypes, entry.type, event.target.checked) })} /><span><strong>{entry.label}</strong></span></label>)}</div>
          </>
        ) : null}
      </section>

      <section className="daily-panel payroll-section">
        <header><h3>الإجازات</h3></header>
        <div className="payroll-flags">{flag("leaves", "تفعيل الإجازات", "أنواعها ورصيد كل نوع في السنة.")}</div>
        {form.leaves ? (
          <>
            <ul className="payroll-types">{leaves.map((row, index) => (
              <li key={index}>
                <input aria-label="اسم الإجازة" maxLength={60} disabled={disabled} value={row.label} onChange={(event) => setLeaves(replace(leaves, index, { label: event.target.value }))} />
                <select aria-label="أجر الإجازة" disabled={disabled} value={row.paid ? "paid" : "unpaid"} onChange={(event) => setLeaves(replace(leaves, index, { paid: event.target.value === "paid" }))}><option value="paid">مدفوعة</option><option value="unpaid">بلا راتب</option></select>
                <input aria-label="أيام السنة" placeholder="بلا حد" inputMode="numeric" disabled={disabled} value={row.days} onChange={(event) => setLeaves(replace(leaves, index, { days: event.target.value.replace(/\D/g, "").slice(0, 3) }))} />
                {disabled ? null : <button type="button" className="ghost-button" onClick={() => setLeaves(leaves.filter((_, at) => at !== index))}>حذف</button>}
              </li>
            ))}</ul>
            {disabled ? null : <button type="button" className="ghost-button payroll-add" onClick={() => setLeaves([...leaves, { label: "", paid: true, days: "" }])}>إضافة نوع إجازة</button>}
            <p className="payroll-note">العدد هو أيام السنة، وفارغ يعني بلا حد. رصيد موظف بعينه للنوع الأول يُحدد في «بيانات العمل».</p>
          </>
        ) : null}
      </section>

      <section className="daily-panel payroll-section">
        <header><h3>العلاوات</h3></header>
        <div className="payroll-flags">{flag("allowances", "تفعيل العلاوات", "تُضاف كل شهر لمن تُعطى له.")}</div>
        {form.allowances ? (
          <>
            <ul className="payroll-types">{allowances.map((row, index) => (
              <li key={index}>
                <input aria-label="اسم العلاوة" maxLength={100} disabled={disabled} value={row.label} onChange={(event) => setAllowances(replace(allowances, index, { label: event.target.value }))} />
                <select aria-label="طريقة حساب العلاوة" disabled={disabled} value={row.unit} onChange={(event) => setAllowances(replace(allowances, index, { unit: event.target.value as AllowanceUnit }))}>{ALLOWANCE_UNITS.map((unit) => <option key={unit.unit} value={unit.unit}>{unit.label}</option>)}</select>
                <input aria-label="قيمة العلاوة" inputMode="decimal" disabled={disabled} value={row.amount} onChange={(event) => setAllowances(replace(allowances, index, { amount: cleanAmount(event.target.value) }))} />
                {disabled ? null : <button type="button" className="ghost-button" onClick={() => setAllowances(allowances.filter((_, at) => at !== index))}>حذف</button>}
              </li>
            ))}</ul>
            {disabled ? null : <button type="button" className="ghost-button payroll-add" onClick={() => setAllowances([...allowances, { label: "", amount: "", unit: "Fixed" }])}>إضافة علاوة للقائمة</button>}
            <p className="payroll-note">هذه قائمة جاهزة للاختيار. العلاوة تُعطى للموظف من «الحساب المالي للموظف».</p>
          </>
        ) : null}
      </section>

      <section className="daily-panel payroll-section">
        <header><h3>الدفع والشاشات</h3></header>
        <div className="payroll-flags">{FLAGS.map((entry) => flag(entry.key, entry.label, entry.hint))}</div>
      </section>

      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {disabled ? <p className="payroll-note">تعديل الإعدادات لمن له صلاحية «إعدادات الرواتب».</p> : changed ? (
        <div className="daily-save"><small>تغييرات لم تُحفظ. تسري على الأيام التي لم تُعتمد بعد.</small><button type="button" className="primary-button" disabled={saving} onClick={() => void run(async () => { await client.saveSettings(next); onSaved(); })}>{saving ? "جارٍ الحفظ…" : "حفظ"}</button><button type="button" className="ghost-button" onClick={reset}>تراجع</button></div>
      ) : null}
    </>
  );
}
