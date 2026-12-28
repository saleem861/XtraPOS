import { useEffect, useState } from "react";
import { deviceHeaders } from "../api/client";
import type { DeviceSession } from "../types/setup";
import { cleanAmount, newRequestId } from "./CashTransferDialogs";
import type { ExpenseDestination } from "./CashExpensesScreen";
import { FullKeyboard } from "./FullKeyboard";
import { ScreenHeader } from "./ScreenHeader";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { WaitingText } from "./Waiting";

interface BudgetRow {
  budgetId: string;
  destination: string;
  amount: number;
  /** «نقد ووصولات»: جزء الوصولات من المبلغ (القديم صفر). */
  receiptsAmount?: number;
  cashAmount?: number;
  note: string | null;
  userName: string;
  paidAt: string;
  approved: boolean;
  approvedBy: string | null;
}

/** الميزانية صالحة: النقد والوصولات ليسا سالبين ومجموعهما أكبر من صفر. يعيد نص الخطأ أو null. */
export function budgetProblem(amount: string, receipts = ""): string | null {
  const cash = amount.trim() === "" ? 0 : Number(amount);
  const papers = receipts.trim() === "" ? 0 : Number(receipts);
  if (!Number.isFinite(cash) || !Number.isFinite(papers) || cash < 0 || papers < 0 || cash + papers <= 0) return "أدخل مبلغ الميزانية.";
  return null;
}

async function readJson<T>(response: Response): Promise<T & { message?: string }> {
  try {
    return await response.json() as T & { message?: string };
  } catch {
    return {} as T & { message?: string };
  }
}

/**
 * شاشة الميزانية من الجرار (بديل زر «ميزانية» → BudgetsFormArabic في النظام القديم): توريد مبلغ من الجرار إلى وجهة
 * محددة (البنك افتراضياً)، ويمكن إضافة وجهة تُعمَّم على كل الفروع. المبلغ يخرج من الجرار فوراً.
 * المدير يرى «تدقيق» بجانب كل سطر غير مدقق (بديل BudgetsApprovingFormArabic).
 */
export function CashBudgetsScreen({ session, desktop, onBack }: { session: DeviceSession; desktop: boolean; onBack: () => void }) {
  const [destinations, setDestinations] = useState<ExpenseDestination[] | null>(null);
  const [budgets, setBudgets] = useState<BudgetRow[]>([]);
  const [canApprove, setCanApprove] = useState(false);
  const [destinationId, setDestinationId] = useState("");
  const [amount, setAmount] = useState("");
  const [receipts, setReceipts] = useState("");
  const [note, setNote] = useState("");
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
      const response = await fetch("/api/cash-budgets", { headers: deviceHeaders(session) });
      const payload = await readJson<{ destinations?: ExpenseDestination[]; budgets?: BudgetRow[]; canApprove?: boolean; canAddDestination?: boolean }>(response);
      if (!response.ok) throw new Error(payload.message || "تعذر تحميل الميزانية.");
      const list = Array.isArray(payload.destinations) ? payload.destinations : [];
      setDestinations(list);
      setBudgets(Array.isArray(payload.budgets) ? payload.budgets : []);
      setCanApprove(Boolean(payload.canApprove));
      setCanAdd(payload.canAddDestination === true);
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
  const problem = budgetProblem(amount, receipts);
  const cashValue = Number(amount || 0);
  const receiptsValue = Number(receipts || 0);

  async function save() {
    setMessage("");
    setSuccess("");
    if (!target) {
      setMessage("اختر وجهة الميزانية.");
      return;
    }
    if (problem) {
      setMessage(problem);
      return;
    }
    setPending(true);
    try {
      const response = await fetch("/api/cash-budgets", {
        method: "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({ requestId, destinationId: target.destinationId, amount: cashValue, receiptsAmount: receiptsValue, note: note.trim() || null }),
      });
      const payload = await readJson<{ budgetId?: string }>(response);
      if (!response.ok || !payload.budgetId) {
        setMessage(payload.message || "تعذر حفظ الميزانية. حاول مرة أخرى.");
        return;
      }
      setSuccess(receiptsValue > 0
        ? `تم تسجيل ميزانية ₪ ${money(cashValue + receiptsValue)} (نقد ₪ ${money(cashValue)} + وصولات ₪ ${money(receiptsValue)}) إلى «${target.name}» وخُصمت من الجرار.`
        : `تم تسجيل ميزانية ₪ ${money(cashValue)} إلى «${target.name}» وخُصمت من الجرار.`);
      setAmount("");
      setReceipts("");
      setNote("");
      setRequestId(newRequestId());
      await load(false);
    } catch {
      // نفس رقم الطلب يبقى: إعادة المحاولة لا تخصم مرتين.
      setMessage("انقطع الاتصال. اضغط «حفظ الميزانية» مرة أخرى؛ لن يُخصم المبلغ مرتين.");
    } finally {
      setPending(false);
    }
  }

  async function addDestination() {
    const name = newName.trim();
    if (!name) {
      setMessage("اكتب اسم وجهة الميزانية.");
      return;
    }
    setMessage("");
    setPending(true);
    try {
      const response = await fetch("/api/cash-budgets/destinations", {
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
      await load(false);
      setDestinationId(payload.destinationId);
    } catch {
      setMessage("انقطع الاتصال. حاول مرة أخرى.");
    } finally {
      setPending(false);
    }
  }

  async function approve(budgetId: string) {
    setMessage("");
    setSuccess("");
    setPending(true);
    try {
      const response = await fetch(`/api/cash-budgets/${budgetId}/approve`, { method: "POST", headers: deviceHeaders(session) });
      const payload = await readJson<{ approved?: boolean }>(response);
      if (!response.ok || !payload.approved) {
        setMessage(payload.message || "تعذر تدقيق الميزانية.");
        return;
      }
      await load(false);
    } catch {
      setMessage("انقطع الاتصال. حاول مرة أخرى.");
    } finally {
      setPending(false);
    }
  }

  const total = budgets.reduce((sum, item) => sum + Number(item.amount || 0), 0);

  return (
    <section className={desktop && keyboardOpen ? "new-customer sales-review cash-expenses cash-budgets has-keyboard" : "new-customer sales-review cash-expenses cash-budgets"} dir="rtl" aria-label="الميزانية">
      <ScreenHeader title="الميزانية" onBack={onBack} />
      <div className="cash-expenses-body">
        <div className="cash-expenses-destinations">
          <div className="cash-expenses-title">
            <strong>وجهة الميزانية</strong>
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
          <div className="cash-expenses-grid" role="radiogroup" aria-label="وجهة الميزانية">
            {(destinations ?? []).map((item) => (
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
            <label>النقد
              <input inputMode="decimal" autoComplete="off" aria-label="مبلغ الميزانية" value={amount} onChange={(event) => setAmount(cleanAmount(event.target.value))} />
            </label>
            <label>الوصولات (فيزا وأوراق)
              <input inputMode="decimal" autoComplete="off" aria-label="وصولات الميزانية" placeholder="لا يوجد" value={receipts} onChange={(event) => setReceipts(cleanAmount(event.target.value))} />
            </label>
            <label>ملاحظات
              <input maxLength={300} aria-label="ملاحظات الميزانية" placeholder="اختياري" value={note} onChange={(event) => setNote(event.target.value)} />
            </label>
            {message ? <p className="form-error">{message}</p> : null}
            {success ? <p className="cash-expenses-success" role="status">{success}</p> : null}
            <button className="primary-button drawer-action" type="submit" disabled={pending || !target || problem !== null}>{pending ? "جاري الحفظ…" : "حفظ الميزانية"}</button>
          </form>
          <div className="cash-expenses-list">
            <div className="cash-expenses-title"><strong>آخر الميزانيات</strong><span>₪ {money(total)}</span></div>
            {budgets.length === 0 ? <p className="cash-expenses-muted">لا توجد ميزانيات بعد.</p> : (
              <ul>
                {budgets.map((item) => (
                  <li key={item.budgetId} className={item.approved ? "is-approved" : undefined}>
                    <span>
                      {item.destination}{item.note ? ` — ${item.note}` : ""}
                      <small>{dateTime(item.paidAt)} · {item.userName}{item.approved ? ` · مدققة${item.approvedBy ? ` (${item.approvedBy})` : ""}` : ""}</small>
                    </span>
                    <b>
                      ₪ {money(Number(item.amount))}
                      {Number(item.receiptsAmount ?? 0) !== 0 ? <small>منها وصولات ₪ {money(Number(item.receiptsAmount))}</small> : null}
                    </b>
                    {canApprove && !item.approved ? (
                      <button className="ghost-button cash-budgets-approve" type="button" disabled={pending} onClick={() => void approve(item.budgetId)}>تدقيق</button>
                    ) : null}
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

function dateTime(value: string) {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "";
  return date.toLocaleString("en-GB", { day: "2-digit", month: "2-digit", hour: "2-digit", minute: "2-digit", hour12: false });
}

function money(value: number) {
  return value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}
