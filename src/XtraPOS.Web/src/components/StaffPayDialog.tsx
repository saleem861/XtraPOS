import { useState } from "react";
import type { PayType, StaffPay } from "../api/attendance";
import { DateInput } from "./DateInput";

const TYPES: { type: PayType; label: string }[] = [
  { type: "Monthly", label: "راتب شهري" },
  { type: "Hourly", label: "بالساعة" },
  { type: "None", label: "بلا راتب" },
];

const amountText = (value: number) => value.toLocaleString("en-US", { maximumFractionDigits: 2 });

export function payText(rate: { payType: PayType; amount: number } | null) {
  if (!rate) return "غير محددة";
  if (rate.payType === "None") return "بلا راتب";
  return `${amountText(rate.amount)} ₪ ${rate.payType === "Monthly" ? "شهرياً" : "للساعة"}`;
}

/**
 * «طبيعة العمل»: راتب شهري بقيمته أو أجر الساعة، ومن أي يوم. تعديل لاحق لا يغيّر حساب الأيام السابقة.
 * أول تحديد يبدأ من أول يوم داوم فيه الموظف، فلا يبقى له يوم بلا راتب.
 */
export function StaffPayDialog({ employee, pay, onSave, onClose }: {
  employee: { userId: string; fullName: string };
  pay: StaffPay;
  onSave: (input: { payType: PayType; amount: number | null; effectiveFrom: string }) => Promise<void>;
  onClose: () => void;
}) {
  const saved = pay.staff.find((entry) => entry.employeeId === employee.userId);
  const firstDay = pay.attendance.find((entry) => entry.employeeId === employee.userId)?.firstDay;
  const uncovered = pay.missing.some((entry) => entry.employeeId === employee.userId);
  const [payType, setPayType] = useState<PayType>(saved?.current?.payType ?? "Monthly");
  const [amount, setAmount] = useState(saved?.current?.amount ? String(saved.current.amount) : "");
  const [from, setFrom] = useState((!saved || uncovered) && firstDay ? firstDay : pay.today);
  const [pending, setPending] = useState(false);
  const [message, setMessage] = useState("");
  const value = Number(amount);

  async function submit() {
    if (payType !== "None" && !(value > 0)) {
      setMessage(payType === "Monthly" ? "أدخل قيمة الراتب الشهري." : "أدخل أجر الساعة.");
      return;
    }
    setPending(true);
    setMessage("");
    try {
      await onSave({ payType, amount: payType === "None" ? null : value, effectiveFrom: from });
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
              <button key={option.type} type="button" aria-pressed={payType === option.type} onClick={() => { if (payType !== option.type) { setPayType(option.type); setAmount(""); } }}>{option.label}</button>
            ))}
          </fieldset>
          {payType !== "None" ? (
            <label>{payType === "Monthly" ? "قيمة الراتب الشهري (₪)" : "أجر الساعة (₪)"}
              <input type="number" inputMode="decimal" min="0" step="0.01" dir="ltr" value={amount} onChange={(event) => setAmount(event.target.value)} />
            </label>
          ) : <p>دوامه يُسجَّل ولا يدخل في تكلفة الرواتب.</p>}
          {payType === "Monthly" && value > 0 ? <p>يُحسب في التقرير {amountText(Math.round(value * 1200 / 365) / 100)} ₪ عن كل يوم، ومنها أيام العطلة.</p> : null}
          {payType === "Hourly" ? <p>يُحسب في التقرير حسب ساعات دوامه المسجلة.</p> : null}
          <label>تسري من
            <DateInput aria-label="تسري من" value={from} onChange={(event) => setFrom(event.target.value)} />
          </label>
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
