import { useEffect, useState } from "react";
import { deviceHeaders } from "../api/client";
import { normalizeLoose } from "../offline/arabicSearch";
import type { DeviceSession } from "../types/setup";
import { cleanAmount, newRequestId } from "./CashTransferDialogs";
import { FullKeyboard } from "./FullKeyboard";
import { ScreenHeader } from "./ScreenHeader";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { WaitingText } from "./Waiting";

export interface ExpenseDestination {
  destinationId: string;
  name: string;
  isDefault: boolean;
  /** سلفة أو مكافأة أو عمل إضافي: لا تُصرف بلا اسم الموظف، وتدخل حسابه في الرواتب. */
  needsEmployee?: boolean;
}

interface ExpenseRow {
  expenseId: string;
  destination: string;
  amount: number;
  note: string | null;
  employeeName?: string | null;
  userName: string;
  spentAt: string;
}

/** المبلغ صالح للنفقة: أكبر من صفر. يعيد نص الخطأ أو null. */
export function expenseProblem(amount: string): string | null {
  const value = Number(amount);
  if (amount.trim() === "" || !Number.isFinite(value) || value <= 0) return "أدخل مبلغ النفقة.";
  return null;
}

/** وجهات فيها كل كلمات البحث، بأي ترتيب وبلا فرق بين أ/ا وة/ه. بحث فارغ = الكل. */
export function filterDestinations(list: ExpenseDestination[], search: string): ExpenseDestination[] {
  const words = normalizeLoose(search).split(" ").filter(Boolean);
  return words.length === 0 ? list : list.filter((item) => {
    const name = normalizeLoose(item.name);
    return words.every((word) => name.includes(word));
  });
}

async function readJson<T>(response: Response): Promise<T & { message?: string }> {
  try {
    return await response.json() as T & { message?: string };
  } catch {
    return {} as T & { message?: string };
  }
}

/**
 * شاشة النفقات من الجرار: وجهات محددة فقط (من OPEXDestinations القديمة)، ويمكن إضافة وجهة تُعمَّم على كل الفروع.
 * النفقة تخرج من الجرار فوراً، فتنقص قيمته المتوقعة عند الرجوع.
 */
export function CashExpensesScreen({ session, desktop, onBack }: { session: DeviceSession; desktop: boolean; onBack: () => void }) {
  const [destinations, setDestinations] = useState<ExpenseDestination[] | null>(null);
  const [expenses, setExpenses] = useState<ExpenseRow[]>([]);
  const [destinationId, setDestinationId] = useState("");
  const [employees, setEmployees] = useState<{ employeeId: string; name: string }[]>([]);
  const [employeeId, setEmployeeId] = useState("");
  const [amount, setAmount] = useState("");
  const [note, setNote] = useState("");
  const [search, setSearch] = useState("");
  const [canAdd, setCanAdd] = useState(false);
  const [adding, setAdding] = useState(false);
  const [newName, setNewName] = useState("");
  const [message, setMessage] = useState("");
  const [success, setSuccess] = useState("");
  const [pending, setPending] = useState(false);
  const [requestId, setRequestId] = useState(newRequestId);
  const [keyboardOpen] = useFullKeyboardVisible();

  async function load(selectDefault: boolean) {
    try {
      const response = await fetch("/api/cash-expenses", { headers: deviceHeaders(session) });
      const payload = await readJson<{ destinations?: ExpenseDestination[]; expenses?: ExpenseRow[]; canAddDestination?: boolean; employees?: { employeeId: string; name: string }[] }>(response);
      if (!response.ok) throw new Error(payload.message || "تعذر تحميل النفقات.");
      const list = Array.isArray(payload.destinations) ? payload.destinations : [];
      setDestinations(list);
      setEmployees(Array.isArray(payload.employees) ? payload.employees : []);
      setCanAdd(payload.canAddDestination === true);
      setExpenses(Array.isArray(payload.expenses) ? payload.expenses : []);
      if (selectDefault) setDestinationId((current) => current || list.find((item) => item.isDefault)?.destinationId || "");
    } catch (error) {
      setDestinations((current) => current ?? []);
      setMessage((error as Error).message);
    }
  }

  useEffect(() => {
    void load(true);
  }, [session]);

  const target = destinations?.find((item) => item.destinationId === destinationId) ?? null;
  const problem = expenseProblem(amount);
  const shown = filterDestinations(destinations ?? [], search);

  async function save() {
    setMessage("");
    setSuccess("");
    if (!target) {
      setMessage("اختر وجهة الإنفاق.");
      return;
    }
    if (target.needsEmployee && !employeeId) {
      setMessage("اختر الموظف.");
      return;
    }
    if (problem) {
      setMessage(problem);
      return;
    }
    setPending(true);
    try {
      const response = await fetch("/api/cash-expenses", {
        method: "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({ requestId, destinationId: target.destinationId, amount: Number(amount), note: note.trim() || null, employeeId: target.needsEmployee ? employeeId : undefined }),
      });
      const payload = await readJson<{ expenseId?: string }>(response);
      if (!response.ok || !payload.expenseId) {
        setMessage(payload.message || "تعذر حفظ النفقة. حاول مرة أخرى.");
        return;
      }
      setSuccess(`تم تسجيل ₪ ${money(Number(amount))} على «${target.name}» وخُصم من الجرار.`);
      setAmount("");
      setEmployeeId("");
      setSearch("");
      setNote("");
      setRequestId(newRequestId());
      await load(false);
    } catch {
      // نفس رقم الطلب يبقى: إعادة المحاولة لا تخصم مرتين.
      setMessage("انقطع الاتصال. اضغط «حفظ النفقة» مرة أخرى؛ لن يُخصم المبلغ مرتين.");
    } finally {
      setPending(false);
    }
  }

  async function addDestination() {
    const name = newName.trim();
    if (!name) {
      setMessage("اكتب اسم وجهة الإنفاق.");
      return;
    }
    setMessage("");
    setPending(true);
    try {
      const response = await fetch("/api/cash-expenses/destinations", {
        method: "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({ name }),
      });
      const payload = await readJson<ExpenseDestination>(response);
      if (!response.ok || !payload.destinationId) {
        setMessage(payload.message || "تعذر إضافة الوجهة.");
        return;
      }
      setAdding(false);
      setNewName("");
      setSearch("");
      await load(false);
      setDestinationId(payload.destinationId);
    } catch {
      setMessage("انقطع الاتصال. حاول مرة أخرى.");
    } finally {
      setPending(false);
    }
  }

  const total = expenses.reduce((sum, item) => sum + Number(item.amount || 0), 0);

  return (
    <section className={desktop && keyboardOpen ? "new-customer sales-review cash-expenses has-keyboard" : "new-customer sales-review cash-expenses"} dir="rtl" aria-label="النفقات">
      <ScreenHeader title="النفقات" onBack={onBack} />
      <div className="cash-expenses-body">
        <div className="cash-expenses-destinations">
          <div className="cash-expenses-title">
            <input
              className="cash-expenses-search"
              type="search"
              autoComplete="off"
              aria-label="بحث في وجهات الإنفاق"
              placeholder="ابحث عن وجهة"
              value={search}
              onChange={(event) => setSearch(event.target.value)}
            />
            {canAdd ? (
              <button className="ghost-button cash-expenses-add" type="button" onClick={() => { setAdding((value) => !value); setMessage(""); }}>
                {adding ? "إلغاء" : "+ وجهة جديدة"}
              </button>
            ) : null}
          </div>
          {canAdd && adding ? (
            <form className="cash-expenses-new" onSubmit={(event) => { event.preventDefault(); void addDestination(); }}>
              <input autoFocus maxLength={100} aria-label="اسم الوجهة الجديدة" placeholder="اسم الوجهة الجديدة" value={newName} onChange={(event) => setNewName(event.target.value)} />
              <button className="primary-button" type="submit" disabled={pending || newName.trim() === ""}>إضافة</button>
            </form>
          ) : null}
          {destinations === null ? <WaitingText className="cash-expenses-muted">جاري التحميل…</WaitingText> : null}
          {destinations !== null && destinations.length === 0 ? <p className="cash-expenses-muted">{canAdd ? "لا توجد وجهات. أضف وجهة جديدة." : "لا توجد وجهات."}</p> : null}
          {destinations !== null && destinations.length > 0 && shown.length === 0 ? <p className="cash-expenses-muted">لا توجد وجهة بهذا الاسم.</p> : null}
          <div className="cash-expenses-grid" role="radiogroup" aria-label="وجهة الإنفاق">
            {shown.map((item) => (
              <button
                key={item.destinationId}
                type="button"
                role="radio"
                aria-checked={item.destinationId === destinationId}
                className={item.destinationId === destinationId ? "cash-expenses-tile is-selected" : "cash-expenses-tile"}
                onClick={() => setDestinationId(item.destinationId)}
              >
                {item.name}
              </button>
            ))}
          </div>
        </div>
        <aside className="cash-expenses-side">
          <form className="cash-expenses-form" onSubmit={(event) => { event.preventDefault(); void save(); }}>
            <div className="cash-expenses-target">
              <span>الوجهة</span>
              <strong>{target ? target.name : "اختر وجهة"}</strong>
            </div>
            {target?.needsEmployee ? (
              <label>الموظف
                <select aria-label="الموظف" value={employeeId} onChange={(event) => setEmployeeId(event.target.value)}>
                  <option value="">اختر الموظف</option>
                  {employees.map((person) => <option key={person.employeeId} value={person.employeeId}>{person.name}</option>)}
                </select>
              </label>
            ) : null}
            <label>المبلغ
              <input inputMode="decimal" autoComplete="off" aria-label="مبلغ النفقة" value={amount} onChange={(event) => setAmount(cleanAmount(event.target.value))} />
            </label>
            <label>توضيح
              <input maxLength={300} aria-label="توضيح النفقة" placeholder="اختياري" value={note} onChange={(event) => setNote(event.target.value)} />
            </label>
            {message ? <p className="form-error">{message}</p> : null}
            {success ? <p className="cash-expenses-success" role="status">{success}</p> : null}
            <button className="primary-button drawer-action" type="submit" disabled={pending || !target || problem !== null || (target.needsEmployee === true && !employeeId)}>{pending ? "جاري الحفظ…" : "حفظ النفقة"}</button>
          </form>
          <div className="cash-expenses-list">
            <div className="cash-expenses-title"><strong>نفقات الجرار</strong><span>₪ {money(total)}</span></div>
            {expenses.length === 0 ? <p className="cash-expenses-muted">لا توجد نفقات بعد.</p> : (
              <ul>
                {expenses.map((item) => (
                  <li key={item.expenseId}>
                    <span>{item.destination}{item.employeeName ? `: ${item.employeeName}` : ""}{item.note ? ` — ${item.note}` : ""}</span>
                    <b>₪ {money(Number(item.amount))}</b>
                  </li>
                ))}
              </ul>
            )}
          </div>
        </aside>
      </div>
      {desktop ? <KeyboardToggle /> : null}
      {desktop && keyboardOpen ? <FullKeyboard onEnter={() => undefined} /> : null}
    </section>
  );
}

function money(value: number) {
  return value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}
