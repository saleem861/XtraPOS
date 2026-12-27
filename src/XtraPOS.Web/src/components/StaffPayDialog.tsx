import { useEffect, useState } from "react";
import type { PayCycle, PayType, StaffPay } from "../api/attendance";
import type { PayrollClient, StaffJob } from "../api/payroll";
import { DateInput } from "./DateInput";
import { JobFields } from "./PayrollDialogs";

const TYPES: { type: PayType; label: string }[] = [
  { type: "Monthly", label: "راتب شهري" },
  { type: "Hourly", label: "بالساعة" },
  { type: "Daily", label: "باليومية" },
  { type: "None", label: "بلا راتب" },
];

const CYCLES: { cycle: PayCycle; label: string }[] = [
  { cycle: "Monthly", label: "شهري" }, { cycle: "Weekly", label: "أسبوعي" }, { cycle: "Daily", label: "يومي" }, { cycle: "Custom", label: "متى أعتمده" },
];
const usualCycle = (type: PayType): PayCycle => (type === "Daily" ? "Daily" : "Monthly");
const AMOUNT_TEXT = { Monthly: "قيمة الراتب الشهري", Hourly: "أجر الساعة", Daily: "أجر اليوم", None: "" } as const;
const NO_JOB: StaffJob = { startDate: null, fixedDate: null, endDate: null, jobTitle: null, bankName: null, bankAccount: null };

const amountText = (value: number) => value.toLocaleString("en-US", { maximumFractionDigits: 2 });

export function payText(rate: { payType: PayType; amount: number } | null) {
  if (!rate) return "غير محددة";
  if (rate.payType === "None") return "بلا راتب";
  return `${amountText(rate.amount)} ₪ ${rate.payType === "Monthly" ? "شهرياً" : rate.payType === "Daily" ? "لليوم" : "للساعة"}`;
}

/**
 * «طبيعة العمل»: راتب شهري أو أجر الساعة أو اليوم، ودورة قسيمته، ومن أي يوم. تعديل لاحق لا يغيّر حساب الأيام السابقة.
 * أول تحديد يبدأ من أول يوم داوم فيه الموظف، فلا يبقى له يوم بلا راتب.
 */
export function StaffPayDialog({ employee, pay, payroll, onSave, onClose }: {
  employee: { userId: string; fullName: string };
  pay: StaffPay;
  /** لخانات العمل الإضافية (بدايته ومسماه وبنكه): لمن له «إعدادات الرواتب»، وإلا لا تظهر. */
  payroll?: PayrollClient;
  onSave: (input: { payType: PayType; amount: number | null; effectiveFrom: string; payCycle: PayCycle | null }) => Promise<void>;
  onClose: () => void;
}) {
  const saved = pay.staff.find((entry) => entry.employeeId === employee.userId);
  const firstDay = pay.attendance.find((entry) => entry.employeeId === employee.userId)?.firstDay;
  const uncovered = pay.missing.some((entry) => entry.employeeId === employee.userId);
  const [payType, setPayType] = useState<PayType>(saved?.current?.payType ?? "Monthly");
  const [amount, setAmount] = useState(saved?.current?.amount ? String(saved.current.amount) : "");
  const [from, setFrom] = useState((!saved || uncovered) && firstDay ? firstDay : pay.today);
  const [cycle, setCycle] = useState<PayCycle>(saved?.current?.payCycle ?? usualCycle(saved?.current?.payType ?? "Monthly"));
  const [job, setJob] = useState<{ saved: string; now: StaffJob } | null>(null);
  useEffect(() => {
    if (!payroll) return;
    let live = true;
    payroll.jobs().then(({ jobs }) => {
      if (!live || !Array.isArray(jobs)) return;
      const { startDate, fixedDate, endDate, jobTitle, bankName, bankAccount } = jobs.find((entry) => entry.employeeId === employee.userId) ?? NO_JOB;
      const now = { startDate, fixedDate, endDate, jobTitle, bankName, bankAccount };
      setJob({ saved: JSON.stringify(now), now });
    }).catch(() => undefined);
    return () => { live = false; };
  }, [payroll, employee.userId]);
  const [pending, setPending] = useState(false);
  const [message, setMessage] = useState("");
  const value = Number(amount);

  async function submit() {
    if (payType !== "None" && !(value > 0)) {
      setMessage(`أدخل ${AMOUNT_TEXT[payType]}.`);
      return;
    }
    setPending(true);
    setMessage("");
    try {
      if (payroll && job && JSON.stringify(job.now) !== job.saved) {
        await payroll.saveJob(employee.userId, job.now);
        setJob({ saved: JSON.stringify(job.now), now: job.now });
      }
      await onSave({ payType, amount: payType === "None" ? null : value, effectiveFrom: from, payCycle: payType === "None" ? null : cycle });
    } catch (error) {
      setMessage(error instanceof Error ? error.message : "تعذر حفظ طبيعة العمل.");
      setPending(false);
    }
  }

  return (
    <div className="modal-backdrop" role="presentation">
      <form className="modal-card" role="dialog" aria-modal="true" aria-labelledby="staff-pay-title" onSubmit={(event) => { event.preventDefault(); void submit(); }}>
        <h2 id="staff-pay-title">طبيعة العمل: {employee.fullName}</h2>
        <div className="user-form">
          <fieldset className="staff-pay-types">
            <legend>كيف يُحسب أجره؟</legend>
            {TYPES.map((option) => (
              <button key={option.type} type="button" aria-pressed={payType === option.type} onClick={() => { if (payType !== option.type) { setPayType(option.type); setCycle(usualCycle(option.type)); setAmount(""); } }}>{option.label}</button>
            ))}
          </fieldset>
          {payType !== "None" ? (
            <label>{AMOUNT_TEXT[payType]} (₪)
              <input type="number" inputMode="decimal" min="0" step="0.01" dir="ltr" value={amount} onChange={(event) => setAmount(event.target.value)} />
            </label>
          ) : <p>دوامه يُسجَّل ولا يدخل في تكلفة الرواتب.</p>}
          {payType === "Monthly" && value > 0 ? <p>يُحسب في التقرير {amountText(Math.round(value * 1200 / 365) / 100)} ₪ عن كل يوم، ومنها أيام العطلة.</p> : null}
          {payType === "Hourly" ? <p>يُحسب في التقرير حسب ساعات دوامه المسجلة.</p> : null}
          {payType === "Daily" ? <p>يُحسب عن كل يوم له فيه دوام مكتمل، مهما تعددت فتراته.</p> : null}
          {payType !== "None" ? (
            <label className="staff-pay-cycle">دورة القسيمة
              <select value={cycle} onChange={(event) => setCycle(event.target.value as PayCycle)}>{CYCLES.map((option) => <option key={option.cycle} value={option.cycle}>{option.label}</option>)}</select>
            </label>
          ) : null}
          <label>تسري من
            <DateInput aria-label="تسري من" value={from} onChange={(event) => setFrom(event.target.value)} />
          </label>
          {job ? <details className="staff-pay-more"><summary>بيانات إضافية (اختياري)</summary><JobFields job={job.now} onChange={(now) => setJob({ ...job, now })} /></details> : null}
        </div>
        {message ? <p className="form-error" role="alert">{message}</p> : null}
        <div className="action-row">
          <button className="primary-button" type="submit" disabled={pending}>{pending ? "جارٍ الحفظ…" : "حفظ"}</button>
          <button className="nav-button" type="button" onClick={onClose}>إغلاق</button>
        </div>
        {saved?.history.length ? (
          <ul className="staff-pay-history" aria-label="السجل">
            {saved.history.map((entry) => <li key={`${entry.effectiveFrom}-${entry.savedAt}`}>{payText(entry)} من {entry.effectiveFrom} (حفظها {entry.savedBy})</li>)}
          </ul>
        ) : null}
      </form>
    </div>
  );
}
