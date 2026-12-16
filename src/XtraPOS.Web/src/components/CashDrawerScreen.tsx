import { useEffect, useMemo, useState, type KeyboardEvent } from "react";
import { deviceHeaders } from "../api/client";
import { usesDesktopCustomerKeyboard } from "../customers/newCustomerForm";
import type { DeviceSession } from "../types/setup";
import { FullKeyboard } from "./FullKeyboard";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import { CashBudgetsScreen } from "./CashBudgetsScreen";
import { CashExpensesScreen } from "./CashExpensesScreen";
import { CashTransferReceiveDialog, CashTransferSendDialog, ReceiveIcon, SendIcon, cleanAmount } from "./CashTransferDialogs";
import { CountTypeDialog, ShiftReportDialog, countTypeLabel, isShiftType, printShiftReport, type CountType } from "./CashShiftReport";

function ExpenseIcon() {
  return (
    <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true" focusable="false">
      <path d="M4 7h16v11H4zM4 11h16M8 15h3" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";

function BudgetIcon() {
  return (
    <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true" focusable="false">
      <path d="M3 10l9-5 9 5M5 10v8M9.5 10v8M14.5 10v8M19 10v8M3 20h18" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round" />
    </svg>
  );
}

interface Denomination {
  denominationId: string;
  unitValue: number;
  displayName: string;
  sortOrder: number;
}

/** اسم سطر المبلغ المؤجل على ورق في عدّ الجرار. يُدخل بقيمته لا بالفئة. */
export const DEFERRED_LABEL = "مبلغ مؤجل (ورقي)";

/** فئة البطاقات (إن فُعّلت في فئات النقد): مجموع دفع البطاقة يُدخل بقيمته ويُحسب كأنه نقد. */
export const CARD_LABEL = "بطاقات";

interface TransferSummary {
  enabled: boolean;
  incoming: number;
}

interface SubmitResult {
  outcome: "Saved" | "Retry" | "Review";
  attempt: number;
  status: "Matched" | "Shortage" | "Surplus";
  difference: number;
  counted?: number;
  deferred?: number;
  card?: number;
  expected?: number;
  countType?: CountType;
  countId: string | null;
  charged: boolean;
  message: string;
}

/**
 * start: من أي بطاقة في قائمة زر «الجرار» فُتحت الشاشة. النفقات والميزانية تفتح شاشتها مباشرة،
 * والرجوع منها يعود إلى شاشة البيع لا إلى العد.
 */
export function CashDrawerScreen({ session, onBack, start = "count" }: { session: DeviceSession; onBack: () => void; start?: "count" | "expense" | "budget" }) {
  const [denominations, setDenominations] = useState<Denomination[]>([]);
  const [quantities, setQuantities] = useState<Record<string, string>>({});
  const [deferred, setDeferred] = useState("");
  const [card, setCard] = useState("");
  const [cardsEnabled, setCardsEnabled] = useState(false);
  const [attempt, setAttempt] = useState(1);
  const [parentCountId, setParentCountId] = useState<string | null>(null);
  const [firstCounted, setFirstCounted] = useState<number | null>(null);
  const [justification, setJustification] = useState("");
  const [review, setReview] = useState<SubmitResult | null>(null);
  const [message, setMessage] = useState("");
  const [shiftOpen, setShiftOpen] = useState(true);
  const [pending, setPending] = useState(false);
  const [focus, setFocus] = useState(0);
  const [transfers, setTransfers] = useState<TransferSummary | null>(null);
  const [transferDialog, setTransferDialog] = useState<"send" | "receive" | null>(null);
  const [loaded, setLoaded] = useState(false);
  const [expected, setExpected] = useState<number | null>(null);
  const [expensesEnabled, setExpensesEnabled] = useState(false);
  const [expensesOpen, setExpensesOpen] = useState(start === "expense");
  const [budgetsEnabled, setBudgetsEnabled] = useState(false);
  const [budgetsOpen, setBudgetsOpen] = useState(start === "budget");
  const [countType, setCountType] = useState<CountType | null>(null);
  const [typeDialog, setTypeDialog] = useState(true);
  /** الجرد محفوظ (بعد العد الثاني أو جرد شيفت): تظهر النتيجة والتبرير والتقرير، ولا تتغير الكميات. */
  const [saved, setSaved] = useState<SubmitResult | null>(null);
  const [savedNote, setSavedNote] = useState("");
  const [reportOpen, setReportOpen] = useState(false);
  const desktop = useDrawerKeyboard();
  const [keyboardOpen] = useFullKeyboardVisible();
  const columns = 3;
  const rows = Math.max(1, Math.ceil((denominations.length + 1 + (cardsEnabled ? 1 : 0)) / columns));
  const deferredValue = deferredAmount(deferred);
  const cardValue = cardsEnabled ? deferredAmount(card) : 0;
  const counted = useMemo(
    () => denominations.reduce((sum, item) => sum + (Number(quantities[item.denominationId] || "0") * item.unitValue), 0) + deferredValue + cardValue,
    [denominations, quantities, deferredValue, cardValue],
  );

  function loadContext(reset: boolean) {
    return fetch("/api/cash-drawer/context", { headers: deviceHeaders(session) })
      .then(async (response) => {
        if (!response.ok) throw new Error("تعذر فتح جرد الجرار.");
        return response.json() as Promise<{
          shiftOpen: boolean;
          denominations: Denomination[];
          cardsEnabled?: boolean;
          transfers?: TransferSummary | null;
          expected?: number | null;
          expensesEnabled?: boolean;
          budgetsEnabled?: boolean;
        }>;
      })
      .then((payload) => {
        // كل شيء يظهر مرة واحدة بعد وصول البيانات، لا على أجزاء.
        setExpected(typeof payload.expected === "number" ? payload.expected : null);
        setExpensesEnabled(Boolean(payload.expensesEnabled));
        setBudgetsEnabled(Boolean(payload.budgetsEnabled));
        setTransfers(payload.transfers?.enabled ? payload.transfers : null);
        setShiftOpen(payload.shiftOpen);
        setDenominations(payload.denominations);
        setCardsEnabled(Boolean(payload.cardsEnabled));
        if (reset) {
          setSaved(null);
          setAttempt(1);
          setParentCountId(null);
          setFirstCounted(null);
        }
      })
      .catch((error: Error) => setMessage(error.message))
      .finally(() => setLoaded(true));
  }

  useEffect(() => {
    if (start !== "count") return;
    void loadContext(true);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [session]);

  async function refreshTransfers() {
    try {
      const response = await fetch("/api/cash-transfers", { headers: deviceHeaders(session) });
      if (!response.ok) return;
      const payload = await response.json() as { incoming?: unknown[] };
      setTransfers((current) => current ? { ...current, incoming: Array.isArray(payload.incoming) ? payload.incoming.length : current.incoming } : current);
    } catch {
      // العدد يبقى كما هو.
    }
  }

  function fieldOrder() {
    return [...document.querySelectorAll<HTMLElement>("[data-drawer-field='qty'], [data-drawer-field='justification']")]
      .filter((field) => field.getClientRects().length > 0);
  }

  function move(event: KeyboardEvent<HTMLElement>) {
    if (event.key !== "Enter") return;
    const fields = fieldOrder();
    const index = fields.indexOf(event.target as HTMLElement);
    if (index < 0) return;
    event.preventDefault();
    fields[(index + 1) % fields.length]?.focus();
  }

  function moveFromPad() {
    const fields = fieldOrder();
    const active = document.activeElement as HTMLElement | null;
    const index = active ? fields.indexOf(active) : focus;
    const next = fields[(Math.max(index, 0) + 1) % Math.max(fields.length, 1)];
    next?.focus();
    if (next) setFocus(fields.indexOf(next));
  }

  /** أي تعديل على الكميات بعد عرض نتيجة العد الثاني يلغي العرض، فيعاد التأكيد. */
  function clearReview() {
    setReview(null);
    setJustification("");
  }

  async function confirm(finish: boolean) {
    setMessage("");
    setPending(true);
    try {
      const response = await fetch("/api/cash-drawer/counts", {
        method: "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({
          parentCountId: attempt === 2 ? parentCountId : null,
          justification: finish && justification.trim() ? justification.trim() : null,
          finish,
          countType: countType ?? "Periodic",
          lines: denominations.map((item) => ({ denominationId: item.denominationId, quantity: Number(quantities[item.denominationId] || "0") })),
          deferredAmount: deferredValue,
          cardAmount: cardValue,
        }),
      });
      let payload: SubmitResult & { message?: string };
      try {
        payload = await response.json() as SubmitResult & { message?: string };
      } catch {
        // رد بلا JSON (خطأ في البرنامج أو انقطاع): يجب أن يرى الكاشير سبباً بدل ألا يحدث شيء.
        setMessage(`تعذر حفظ الجرد (رمز ${response.status}). أعد المحاولة، وإن تكرر أبلغ المدير.`);
        return;
      }
      if (!response.ok || !payload || !payload.outcome) {
        setMessage(payload?.message || `تعذر حفظ الجرد (رمز ${response.status}).`);
        return;
      }
      if (payload.outcome === "Review") {
        setReview(payload);
        return;
      }
      if (payload.outcome === "Retry") {
        setAttempt(2);
        setParentCountId(payload.countId);
        setFirstCounted(payload.counted ?? counted);
        setQuantities({});
        setDeferred("");
        setCard("");
        clearReview();
        setMessage("");
        return;
      }
      // الجرد الدوري المطابق من أول مرة: يعود للشاشة السابقة (مثل شاشة البيع).
      if (payload.attempt === 1 && payload.status === "Matched" && !isShiftType(payload.countType ?? countType)) {
        onBack();
        return;
      }
      // غير ذلك تبقى النتيجة ظاهرة: التبرير الاختياري وتقرير الشيفت.
      setReview(null);
      setSaved({ ...payload, countType: payload.countType ?? countType ?? "Periodic" });
      setSavedNote("");
    } catch {
      setMessage("تعذر الاتصال ببرنامج الفرع. تحقق من الاتصال وأعد المحاولة.");
    } finally {
      setPending(false);
    }
  }

  async function saveJustification() {
    if (!saved?.countId || !justification.trim()) return;
    setMessage("");
    setPending(true);
    try {
      const response = await fetch(`/api/cash-drawer/counts/${saved.countId}/justification`, {
        method: "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({ justification: justification.trim() }),
      });
      const payload = await response.json().catch(() => null) as { message?: string } | null;
      if (!response.ok) {
        setMessage(payload?.message || `تعذر حفظ التبرير (رمز ${response.status}).`);
        return;
      }
      setSavedNote("تم حفظ التبرير.");
    } catch {
      setMessage("تعذر الاتصال ببرنامج الفرع. تحقق من الاتصال وأعد المحاولة.");
    } finally {
      setPending(false);
    }
  }

  async function printReport() {
    if (!saved?.countId) return;
    setMessage(await printShiftReport(session, saved.countId));
  }

  if (expensesOpen) {
    return <CashExpensesScreen session={session} desktop={desktop} onBack={() => { if (start !== "count") { onBack(); return; } setExpensesOpen(false); void loadContext(false); }} />;
  }

  if (budgetsOpen) {
    return <CashBudgetsScreen session={session} desktop={desktop} onBack={() => { if (start !== "count") { onBack(); return; } setBudgetsOpen(false); void loadContext(false); }} />;
  }

  if (!loaded) {
    return (
      <section className="new-customer sales-review" dir="rtl" aria-label="جرد الجرار">
        <ScreenHeader title="جرد الجرار" onBack={onBack} />
        <div className="drawer-loading"><Waiting compact label="جاري فتح الجرار" /></div>
      </section>
    );
  }

  const result = saved ?? review;
  return (
    <section className={desktop && keyboardOpen ? "new-customer sales-review has-keyboard" : "new-customer sales-review"} dir="rtl" aria-label="جرد الجرار" onKeyDown={move}>
      <ScreenHeader title="جرد الجرار" onBack={onBack} />
        <div className="sales-review-body drawer-body">
          <aside className="sales-review-actions drawer-side">
            {transfers || expensesEnabled || budgetsEnabled ? (
              <div className="drawer-quick" role="group" aria-label="إجراءات سريعة">
                {transfers ? (
                  <>
                <button className="drawer-quick-button is-send" type="button" onClick={() => setTransferDialog("send")}>
                  <SendIcon />
                  <span>تحويل</span>
                </button>
                <button className="drawer-quick-button is-receive" type="button" onClick={() => setTransferDialog("receive")}>
                  <ReceiveIcon />
                  <span>استقبال</span>
                  {transfers.incoming > 0 ? <b className="drawer-quick-badge" aria-label={`${transfers.incoming} بانتظار الاستلام`}>{transfers.incoming}</b> : null}
                </button>
                  </>
                ) : null}
                {expensesEnabled ? (
                  <button className="drawer-quick-button is-expense" type="button" onClick={() => setExpensesOpen(true)}>
                    <ExpenseIcon />
                    <span>نفقات</span>
                  </button>
                ) : null}
                {budgetsEnabled ? (
                  <button className="drawer-quick-button is-budget" type="button" onClick={() => setBudgetsOpen(true)}>
                    <BudgetIcon />
                    <span>ميزانية</span>
                  </button>
                ) : null}
              </div>
            ) : null}
            {countType ? (
              <button
                className={`drawer-type-chip is-${countType.toLowerCase()}`}
                type="button"
                disabled={attempt !== 1 || saved !== null}
                aria-label={`نوع الجرد: ${countTypeLabel(countType)}`}
                onClick={() => setTypeDialog(true)}
              >
                {countTypeLabel(countType)}
              </button>
            ) : null}
            {expected !== null ? (
              <article className="drawer-expected"><span>قيمة الجرار</span><strong>₪ {money(expected)}</strong></article>
            ) : null}
            {attempt === 2 ? (
              <div className="drawer-counts">
                <article className="drawer-total"><span>العد الأول</span><strong>₪ {money(firstCounted ?? 0)}</strong></article>
                <p className="drawer-recount">المجموع المعدود لا يطابق الرصيد المتوقع. أعد العد.</p>
                <article className="drawer-total"><span>العد الثاني</span><strong>₪ {money(counted)}</strong></article>
              </div>
            ) : (
              <article className="drawer-total"><span>العد الأول</span><strong>₪ {money(counted)}</strong></article>
            )}
            {result ? (
              <div className="drawer-result" role="group" aria-label="نتيجة الجرد">
                <article className="drawer-result-box"><span>مبلغ الجرار المفترض</span><strong>₪ {money(result.expected ?? 0)}</strong></article>
                <article className="drawer-result-box"><span>الفارق</span><strong>₪ {money(Math.abs(result.difference))}</strong></article>
                <article className={`drawer-result-box is-${result.status.toLowerCase()}`}><span>الحالة</span><strong>{statusLabel(result.status)}</strong></article>
                {result.status !== "Matched" ? (
                  <label className="drawer-note">التبرير (اختياري)
                    <textarea data-drawer-field="justification" value={justification} onChange={(event) => { setSavedNote(""); setJustification(event.target.value); }} rows={2} />
                  </label>
                ) : null}
                {saved && saved.status !== "Matched" && justification.trim() ? (
                  <button className="ghost-button drawer-justify" type="button" disabled={pending} onClick={() => void saveJustification()}>حفظ التبرير</button>
                ) : null}
                {savedNote ? <p className="drawer-saved-note" role="status">{savedNote}</p> : null}
              </div>
            ) : null}
            {message ? <p className="form-error">{message}</p> : null}
            {!shiftOpen ? <p className="form-error">افتح الوردية قبل جرد الجرار.</p> : null}
            {saved ? (
              <>
                {isShiftType(saved.countType) && saved.countId ? (
                  <div className="drawer-report-actions" role="group" aria-label="تقرير الشيفت">
                    <button className="ghost-button" type="button" onClick={() => setReportOpen(true)}>استعراض التقرير</button>
                    <button className="ghost-button" type="button" onClick={() => void printReport()}>طباعة التقرير</button>
                  </div>
                ) : null}
                <button className="primary-button drawer-action" type="button" disabled={pending} onClick={onBack}>إنهاء</button>
              </>
            ) : review ? (
              // استجابة قديمة (Review) من برنامج فرع لم يُحدَّث: الحفظ بزر التأكيد نفسه.
              <button className="primary-button drawer-action" type="button" disabled={pending || !shiftOpen} onClick={() => void confirm(true)}>تأكيد العد</button>
            ) : (
              <button className="primary-button drawer-action" type="button" disabled={pending || !shiftOpen || !countType} onClick={() => void confirm(true)}>تأكيد العد</button>
            )}
            {saved ? null : (
              <button className="ghost-button drawer-action drawer-clear" type="button" onClick={() => { setQuantities({}); setDeferred(""); setCard(""); clearReview(); }}>مسح الكميات</button>
            )}
          </aside>
          <div className="drawer-grid" style={{ gridTemplateColumns: `repeat(${columns}, minmax(0, 1fr))`, gridTemplateRows: `repeat(${rows}, minmax(0, 1fr))` }}>
            {denominations.map((item, index) => (
              <article key={item.denominationId} className={focus === index ? "is-focus" : undefined}>
                <strong>{item.displayName}</strong>
                <input
                  data-drawer-field="qty"
                  inputMode="numeric"
                  aria-label={`كمية ${item.displayName}`}
                  readOnly={saved !== null}
                  value={quantities[item.denominationId] ?? ""}
                  onFocus={() => setFocus(index)}
                  onChange={(event) => { clearReview(); setQuantities((current) => ({ ...current, [item.denominationId]: event.target.value.replace(/\D/g, "") })); }}
                />
                <span>القيمة ₪ {money(Number(quantities[item.denominationId] || "0") * item.unitValue)}</span>
              </article>
            ))}
            <article className={focus === denominations.length ? "drawer-deferred is-focus" : "drawer-deferred"}>
              <strong>{DEFERRED_LABEL}</strong>
              <input
                data-drawer-field="qty"
                inputMode="decimal"
                aria-label={DEFERRED_LABEL}
                placeholder="المبلغ"
                readOnly={saved !== null}
                value={deferred}
                onFocus={() => setFocus(denominations.length)}
                onChange={(event) => { clearReview(); setDeferred(cleanAmount(event.target.value)); }}
              />
              <span>بقيمة المبلغ ₪ {money(deferredValue)}</span>
            </article>
            {cardsEnabled ? (
              <article className={focus === denominations.length + 1 ? "drawer-deferred drawer-card is-focus" : "drawer-deferred drawer-card"}>
                <strong>{CARD_LABEL}</strong>
                <input
                  data-drawer-field="qty"
                  inputMode="decimal"
                  aria-label={CARD_LABEL}
                  placeholder="مجموع البطاقات"
                  readOnly={saved !== null}
                  value={card}
                  onFocus={() => setFocus(denominations.length + 1)}
                  onChange={(event) => { clearReview(); setCard(cleanAmount(event.target.value)); }}
                />
                <span>بقيمة المبلغ ₪ {money(cardValue)}</span>
              </article>
            ) : null}
          </div>
        </div>
      {desktop ? (
        <KeyboardToggle />
      ) : null}
      {desktop && keyboardOpen ? <FullKeyboard onEnter={moveFromPad} /> : null}
      {transferDialog === "send" ? (
        <CashTransferSendDialog session={session} onClose={() => setTransferDialog(null)} onSent={() => undefined} />
      ) : null}
      {transferDialog === "receive" ? (
        <CashTransferReceiveDialog session={session} onClose={() => { setTransferDialog(null); void refreshTransfers(); }} onChanged={() => void refreshTransfers()} />
      ) : null}
      {typeDialog && !saved ? (
        <CountTypeDialog
          initial={countType}
          onBack={() => { if (countType) setTypeDialog(false); else onBack(); }}
          onConfirm={(type) => { setCountType(type); setTypeDialog(false); }}
        />
      ) : null}
      {reportOpen && saved?.countId ? (
        <ShiftReportDialog session={session} countId={saved.countId} onClose={() => setReportOpen(false)} />
      ) : null}
      {pending ? (
        <div className="drawer-wait">
          <Waiting compact label="جاري حفظ العد" />
        </div>
      ) : null}
    </section>
  );
}

function deferredAmount(text: string) {
  const value = Number(text);
  return Number.isFinite(value) && value > 0 ? value : 0;
}

function statusLabel(status: SubmitResult["status"]) {
  return status === "Matched" ? "مطابق" : status === "Shortage" ? "نقص" : "زيادة";
}

function money(value: number) {
  return value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

function useDrawerKeyboard() {
  const [enabled, setEnabled] = useState(usesDesktopCustomerKeyboard() || landscapeTablet());
  useEffect(() => {
    const media = window.matchMedia("(pointer: fine) and (hover: hover), (orientation: landscape) and (min-width: 900px)");
    const update = () => setEnabled(media.matches);
    update();
    media.addEventListener("change", update);
    return () => media.removeEventListener("change", update);
  }, []);
  return enabled;
}

function landscapeTablet() {
  return typeof window.matchMedia === "function"
    && window.matchMedia("(orientation: landscape) and (min-width: 900px)").matches;
}
