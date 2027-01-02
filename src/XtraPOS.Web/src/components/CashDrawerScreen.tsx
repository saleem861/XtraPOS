import { useEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { deviceHeaders } from "../api/client";
import { usesDesktopCustomerKeyboard } from "../customers/newCustomerForm";
import type { DeviceSession } from "../types/setup";
import { FullKeyboard, writeFocused } from "./FullKeyboard";
import { PosPadCard } from "./PosNumberPad";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import { CashBudgetsScreen } from "./CashBudgetsScreen";
import { CashExpensesScreen } from "./CashExpensesScreen";
import { cleanAmount } from "./CashTransferDialogs";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { CountTypeDialog, ShiftReportDialog, countTypeLabel, isShiftType, printShiftReport, type CountType } from "./CashShiftReport";

interface Denomination {
  denominationId: string;
  unitValue: number;
  displayName: string;
  sortOrder: number;
}

/** اسم سطر المبلغ المؤجل على ورق في عدّ الجرار. يُدخل بقيمته لا بالفئة. */
export const DEFERRED_LABEL = "مبلغ مؤجل (ورقي)";

/** فئة البطاقات (إن فُعّلت في فئات النقد): مجموع دفع البطاقة يُدخل بقيمته ويُحسب كأنه نقد. */
export const CARD_LABEL = "بطاقات ووصولات";

/** أين الفارق: في النقد أو في البطاقات والوصولات (يظهر فقط حين يكون في الوصولات فارق). */
export function splitDifference(result: Pick<SubmitResult, "cashDifference" | "receiptsDifference">): string {
  const cash = Number(result.cashDifference ?? 0);
  const receipts = Number(result.receiptsDifference ?? 0);
  if (Math.abs(receipts) < 0.005) return "";
  const word = (value: number) => (value < 0 ? "نقص" : "زيادة");
  const money2 = (value: number) => Math.abs(value).toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  const parts = [];
  if (Math.abs(cash) >= 0.005) parts.push(`النقد: ${word(cash)} ₪ ${money2(cash)}`);
  parts.push(`${CARD_LABEL}: ${word(receipts)} ₪ ${money2(receipts)}`);
  return parts.join(" · ");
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
  /** «نقد ووصولات»: المتوقع والفارق لكل خانة. */
  expectedCash?: number;
  expectedReceipts?: number;
  cashDifference?: number;
  receiptsDifference?: number;
  countType?: CountType;
  countId: string | null;
  charged: boolean;
  message: string;
}

/**
 * start: من أي بطاقة في قائمة زر «الجرار» فُتحت الشاشة. النفقات والميزانية تفتح شاشتها مباشرة،
 * والرجوع منها يعود إلى شاشة البيع لا إلى العد.
 */
export function CashDrawerScreen({ session, onBack, start = "count", onCountTypeChosen }: {
  session: DeviceSession;
  onBack: () => void;
  start?: "count" | "expense" | "budget";
  /** يُستدعى مرة واحدة عند أول اختيار لنوع الجرد: شاشة البيع تفتح الدرج عندها (طلب المالك 16 ديسمبر 2026). */
  onCountTypeChosen?: () => void;
}) {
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
  const [loaded, setLoaded] = useState(false);
  const [expected, setExpected] = useState<number | null>(null);
  const [expectedReceipts, setExpectedReceipts] = useState<number | null>(null);
  const [expensesOpen, setExpensesOpen] = useState(start === "expense");
  const [budgetsOpen, setBudgetsOpen] = useState(start === "budget");
  const [countType, setCountType] = useState<CountType | null>(null);
  const [typeDialog, setTypeDialog] = useState(true);
  /** الجرد محفوظ (بعد العد الثاني أو جرد شيفت): تظهر النتيجة والتبرير والتقرير، ولا تتغير الكميات. */
  const [saved, setSaved] = useState<SubmitResult | null>(null);
  const [savedNote, setSavedNote] = useState("");
  const [reportOpen, setReportOpen] = useState(false);
  /** الجرد الدوري المطابق من أول مرة: تظهر إشارة «الجرد صحيح» لحظة ثم تعود الشاشة وحدها. */
  const [autoReturn, setAutoReturn] = useState(false);
  const successRef = useRef<HTMLDivElement | null>(null);
  const backRef = useRef(onBack);
  backRef.current = onBack;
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
          expected?: number | null;
          expectedReceipts?: number | null;
        }>;
      })
      .then((payload) => {
        // كل شيء يظهر مرة واحدة بعد وصول البيانات، لا على أجزاء.
        setExpected(typeof payload.expected === "number" ? payload.expected : null);
        setExpectedReceipts(typeof payload.expectedReceipts === "number" ? payload.expectedReceipts : null);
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

  /** لوحة الأرقام الثابتة: تكتب في الخانة المحددة، وإن لم تكن خانة محددة ففي آخر خانة كان المؤشر فيها. */
  function pressPad(key: string) {
    if (key === "Enter") { moveFromPad(); return; }
    const fields = fieldOrder();
    if (!fields.includes(document.activeElement as HTMLElement)) fields[focus]?.focus();
    if (key === "Del") writeFocused("", true, true);
    else if (key === "BS") writeFocused("", true);
    else writeFocused(key);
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
      // الجرد الدوري المطابق من أول مرة: تظهر إشارة «الجرد صحيح» ثم يعود للشاشة السابقة (مثل شاشة البيع).
      // غير ذلك تبقى النتيجة ظاهرة: التبرير الاختياري وتقرير الشيفت.
      setAutoReturn(payload.attempt === 1 && payload.status === "Matched" && !isShiftType(payload.countType ?? countType));
      setReview(null);
      setSaved({ ...payload, countType: payload.countType ?? countType ?? "Periodic" });
      setSavedNote("");
    } catch {
      setMessage("تعذر الاتصال ببرنامج الفرع. تحقق من الاتصال وأعد المحاولة.");
    } finally {
      setPending(false);
    }
  }

  const matchedSaved = saved?.status === "Matched";
  useEffect(() => {
    if (!matchedSaved) return;
    // على الهاتف اللوحة تحت الفئات: تُمرَّر الإشارة إلى العين.
    if (document.documentElement.classList.contains("is-phone")) {
      successRef.current?.scrollIntoView?.({ block: "nearest", behavior: "smooth" });
    }
    if (!autoReturn) return;
    const timer = window.setTimeout(() => backRef.current(), SUCCESS_RETURN_MS);
    return () => window.clearTimeout(timer);
  }, [matchedSaved, autoReturn]);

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
  // الجرد المطابق المحفوظ لا خانات فيه للكتابة: تُخفى لوحة المفاتيح لتظهر إشارة «الجرد صحيح» كاملة.
  const keyboardShown = desktop && keyboardOpen && !matchedSaved;
  // لوحة الأرقام ثابتة يميناً مثل شاشة البيع (المالك 2 يناير 2027)، وزر الإظهار والإخفاء للوحة الأحرف وحدها.
  // بعد الحفظ لا كميات تُكتب، فيأخذ مكانها التبرير وأزرار التقرير.
  const padShown = desktop && !saved;
  return (
    <section className={keyboardShown || padShown ? "new-customer sales-review has-keyboard" : "new-customer sales-review"} dir="rtl" aria-label="جرد الجرار" onKeyDown={move}>
      <ScreenHeader title="جرد الجرار" onBack={onBack} />
        <div className={desktop ? "sales-review-body drawer-body has-pad" : "sales-review-body drawer-body"}>
          <aside className="sales-review-actions drawer-side">
            <div className="drawer-side-info">
              {/* التحويل والاستقبال والنفقات والميزانية تُختار من بطاقات زر «الجرار» قبل العد، فلا أزرار لها هنا (المالك 16 ديسمبر 2026). */}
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
                <article className="drawer-expected">
                  <span>قيمة الجرار</span>
                  <strong>₪ {money(expected)}</strong>
                  {expectedReceipts !== null && expectedReceipts !== 0 ? (
                    <small className="drawer-split">نقد ₪ {money(expected - expectedReceipts)} · {CARD_LABEL} ₪ {money(expectedReceipts)}</small>
                  ) : null}
                </article>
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
              {/* المطابق المحفوظ تكفيه إشارة «الجرد صحيح» تحت الأزرار، فلا تُكرر مربعات النتيجة (تتسع اللوحة مع لوحة المفاتيح). */}
              {result && !(saved && saved.status === "Matched") ? (
                <div className="drawer-result" role="group" aria-label="نتيجة الجرد">
                  <article className="drawer-result-box"><span>مبلغ الجرار المفترض</span><strong>₪ {money(result.expected ?? 0)}</strong></article>
                  <article className="drawer-result-box">
                    <span>الفارق</span>
                    <strong>₪ {money(Math.abs(result.difference))}</strong>
                    {splitDifference(result) ? <small className="drawer-split">{splitDifference(result)}</small> : null}
                  </article>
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
              {saved && saved.status === "Matched" ? (
                <div className="drawer-success" role="status" ref={successRef} aria-label="الجرد صحيح">
                  <svg className="drawer-success-icon" viewBox="0 0 52 52" aria-hidden="true">
                    <circle className="drawer-success-ring" cx="26" cy="26" r="24" />
                    <path className="drawer-success-check" d="M15 27.5l7.5 7.5L37.5 19" />
                  </svg>
                  <div className="drawer-success-text">
                    <strong>الجرد صحيح</strong>
                    <span>{saved.attempt === 2 ? "مطابق في التأكيد الثاني" : "مطابق من التأكيد الأول"}</span>
                  </div>
                </div>
              ) : null}
              {saved ? null : (
                <button className="ghost-button drawer-action drawer-clear" type="button" onClick={() => { setQuantities({}); setDeferred(""); setCard(""); clearReview(); }}>مسح الكميات</button>
              )}
            </div>
            {padShown ? <div className="pos-sidebar pos-pro drawer-pad"><PosPadCard onKey={pressPad} /></div> : null}
          </aside>
          <div className="drawer-main">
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
                <span>القيمة ₪ {money(deferredValue)}</span>
              </article>
              {cardsEnabled ? (
                <article className={focus === denominations.length + 1 ? "drawer-deferred drawer-card is-focus" : "drawer-deferred drawer-card"}>
                  <strong>{CARD_LABEL}</strong>
                  <input
                    data-drawer-field="qty"
                    inputMode="decimal"
                    aria-label={CARD_LABEL}
                    placeholder="المجموع"
                    readOnly={saved !== null}
                    value={card}
                    onFocus={() => setFocus(denominations.length + 1)}
                    onChange={(event) => { clearReview(); setCard(cleanAmount(event.target.value)); }}
                  />
                  <span>القيمة ₪ {money(cardValue)}</span>
                </article>
              ) : null}
            </div>
            {desktop && !matchedSaved ? <KeyboardToggle lettersOnly /> : null}
            {keyboardShown ? <FullKeyboard withPad={false} onEnter={moveFromPad} /> : null}
          </div>
        </div>
      {typeDialog && !saved ? (
        <CountTypeDialog
          initial={countType}
          onBack={() => { if (countType) setTypeDialog(false); else onBack(); }}
          onConfirm={(type) => { if (!countType) onCountTypeChosen?.(); setCountType(type); setTypeDialog(false); }}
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

/** مدة ظهور إشارة «الجرد صحيح» قبل العودة التلقائية في الجرد الدوري المطابق من أول مرة. */
export const SUCCESS_RETURN_MS = 1800;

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
