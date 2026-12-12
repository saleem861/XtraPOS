import { useEffect, useMemo, useState, type KeyboardEvent } from "react";
import { deviceHeaders } from "../api/client";
import { usesDesktopCustomerKeyboard } from "../customers/newCustomerForm";
import type { DeviceSession } from "../types/setup";
import { FullKeyboard } from "./FullKeyboard";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import { CashTransferReceiveDialog, CashTransferSendDialog, ReceiveIcon, SendIcon, cleanAmount } from "./CashTransferDialogs";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";

interface Denomination {
  denominationId: string;
  unitValue: number;
  displayName: string;
  sortOrder: number;
}

/** اسم سطر المبلغ المؤجل على ورق في عدّ الجرار. يُدخل بقيمته لا بالفئة. */
export const DEFERRED_LABEL = "مبلغ مؤجل (ورقة)";

/** فئة البطاقات (إن فُعّلت في فئات النقد): مجموع دفع البطاقة يُدخل بقيمته ويُحسب كأنه نقد. */
export const CARD_LABEL = "بطاقات";

interface TransferSummary {
  enabled: boolean;
  incoming: number;
}

interface SubmitResult {
  outcome: "Saved" | "Retry" | "NeedJustification";
  attempt: number;
  status: "Matched" | "Shortage" | "Surplus";
  difference: number;
  counted?: number;
  deferred?: number;
  card?: number;
  countId: string | null;
  charged: boolean;
  message: string;
}

export function CashDrawerScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const [denominations, setDenominations] = useState<Denomination[]>([]);
  const [quantities, setQuantities] = useState<Record<string, string>>({});
  const [deferred, setDeferred] = useState("");
  const [card, setCard] = useState("");
  const [cardsEnabled, setCardsEnabled] = useState(false);
  const [attempt, setAttempt] = useState(1);
  const [parentCountId, setParentCountId] = useState<string | null>(null);
  const [firstCounted, setFirstCounted] = useState<number | null>(null);
  const [justification, setJustification] = useState("");
  const [askJustification, setAskJustification] = useState(false);
  const [message, setMessage] = useState("");
  const [done, setDone] = useState<SubmitResult | null>(null);
  const [shiftOpen, setShiftOpen] = useState(true);
  const [pending, setPending] = useState(false);
  const [focus, setFocus] = useState(0);
  const [transfers, setTransfers] = useState<TransferSummary | null>(null);
  const [transferDialog, setTransferDialog] = useState<"send" | "receive" | null>(null);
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

  useEffect(() => {
    void fetch("/api/cash-drawer/context", { headers: deviceHeaders(session) })
      .then(async (response) => {
        if (!response.ok) throw new Error("تعذر فتح جرد الجرار.");
        return response.json() as Promise<{ shiftOpen: boolean; denominations: Denomination[]; cardsEnabled?: boolean; transfers?: TransferSummary | null }>;
      })
      .then((payload) => {
        setTransfers(payload.transfers?.enabled ? payload.transfers : null);
        setShiftOpen(payload.shiftOpen);
        setDenominations(payload.denominations);
        setCardsEnabled(Boolean(payload.cardsEnabled));
        setAttempt(1);
        setParentCountId(null);
        setFirstCounted(null);
      })
      .catch((error: Error) => setMessage(error.message));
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

  async function confirm() {
    setMessage("");
    setPending(true);
    try {
      const response = await fetch("/api/cash-drawer/counts", {
        method: "POST",
        headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
        body: JSON.stringify({
          parentCountId: attempt === 2 ? parentCountId : null,
          justification: askJustification ? justification : null,
          lines: denominations.map((item) => ({ denominationId: item.denominationId, quantity: Number(quantities[item.denominationId] || "0") })),
          deferredAmount: deferredValue,
          cardAmount: cardValue,
        }),
      });
      const payload = await response.json() as SubmitResult & { message?: string };
      if (!response.ok) {
        setMessage(payload.message || "تعذر حفظ الجرد.");
        return;
      }
      if (payload.outcome === "NeedJustification") {
        setAskJustification(true);
        setMessage(payload.message);
        window.setTimeout(() => document.querySelector<HTMLElement>("[data-drawer-field='justification']")?.focus(), 0);
        return;
      }
      if (payload.outcome === "Retry") {
        setAttempt(2);
        setParentCountId(payload.countId);
        setFirstCounted(payload.counted ?? counted);
        setQuantities({});
        setDeferred("");
        setCard("");
        setJustification("");
        setAskJustification(false);
        setMessage("");
        return;
      }
      setDone(payload);
    } finally {
      setPending(false);
    }
  }

  return (
    <section className={desktop && keyboardOpen ? "new-customer sales-review has-keyboard" : "new-customer sales-review"} dir="rtl" aria-label="جرد الجرار" onKeyDown={move}>
      <ScreenHeader title="جرد الجرار" onBack={onBack} />
      {done ? (
        <div className="drawer-done">
          <strong>تم الجرد</strong>
          <span>المجموع المعدود ₪ {money(done.counted ?? 0)}</span>
          {done.deferred ? <span>منه {DEFERRED_LABEL} ₪ {money(done.deferred)}</span> : null}
          {done.card ? <span>منه {CARD_LABEL} ₪ {money(done.card)}</span> : null}
          <span>النتيجة: {done.status === "Matched" ? "مطابق" : done.status === "Shortage" ? "نقص" : "زيادة"}</span>
          <span>الفارق ₪ {money(Math.abs(done.difference))}</span>
          {done.charged ? <p className="drawer-charge">النقص يُخصم على الموظف.</p> : null}
          <button className="primary-button" type="button" onClick={onBack}>رجوع</button>
        </div>
      ) : (
        <div className="sales-review-body drawer-body">
          <aside className="sales-review-actions drawer-side">
            {transfers ? (
              <div className="drawer-quick" role="group" aria-label="إجراءات سريعة">
                <button className="drawer-quick-button is-send" type="button" onClick={() => setTransferDialog("send")}>
                  <SendIcon />
                  <span>تحويل</span>
                </button>
                <button className="drawer-quick-button is-receive" type="button" onClick={() => setTransferDialog("receive")}>
                  <ReceiveIcon />
                  <span>استقبال</span>
                  {transfers.incoming > 0 ? <b className="drawer-quick-badge" aria-label={`${transfers.incoming} بانتظار الاستلام`}>{transfers.incoming}</b> : null}
                </button>
              </div>
            ) : null}
            {attempt === 2 ? (
              <div className="drawer-counts">
                <article><span>العد الأول</span><strong>₪ {money(firstCounted ?? 0)}</strong></article>
                <p className="drawer-recount">المجموع المعدود لا يطابق الرصيد المتوقع. أعد العد.</p>
                <article><span>العد الثاني</span><strong>₪ {money(counted)}</strong></article>
              </div>
            ) : (
              <article><span>العد الأول</span><strong>₪ {money(counted)}</strong></article>
            )}
            {askJustification ? (
              <label className="drawer-note">تبرير الموظف
                <textarea data-drawer-field="justification" value={justification} onChange={(event) => setJustification(event.target.value)} rows={2} />
              </label>
            ) : null}
            {message ? <p className="form-error">{message}</p> : null}
            {!shiftOpen ? <p className="form-error">افتح الوردية قبل جرد الجرار.</p> : null}
            <button className="primary-button" type="button" disabled={pending || !shiftOpen || (askJustification && justification.trim().length === 0)} onClick={() => void confirm()}>تأكيد العد</button>
            <button className="ghost-button drawer-clear" type="button" onClick={() => { setQuantities({}); setDeferred(""); setCard(""); }}>مسح الكميات</button>
          </aside>
          <div className="drawer-grid" style={{ gridTemplateColumns: `repeat(${columns}, minmax(0, 1fr))`, gridTemplateRows: `repeat(${rows}, minmax(0, 1fr))` }}>
            {denominations.map((item, index) => (
              <article key={item.denominationId} className={focus === index ? "is-focus" : undefined}>
                <strong>{item.displayName}</strong>
                <input
                  data-drawer-field="qty"
                  inputMode="numeric"
                  aria-label={`كمية ${item.displayName}`}
                  value={quantities[item.denominationId] ?? ""}
                  onFocus={() => setFocus(index)}
                  onChange={(event) => setQuantities((current) => ({ ...current, [item.denominationId]: event.target.value.replace(/\D/g, "") }))}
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
                value={deferred}
                onFocus={() => setFocus(denominations.length)}
                onChange={(event) => setDeferred(cleanAmount(event.target.value))}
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
                  value={card}
                  onFocus={() => setFocus(denominations.length + 1)}
                  onChange={(event) => setCard(cleanAmount(event.target.value))}
                />
                <span>بقيمة المبلغ ₪ {money(cardValue)}</span>
              </article>
            ) : null}
          </div>
        </div>
      )}
      {desktop && !done ? (
        <KeyboardToggle />
      ) : null}
      {desktop && keyboardOpen && !done ? <FullKeyboard onEnter={moveFromPad} /> : null}
      {transferDialog === "send" ? (
        <CashTransferSendDialog session={session} onClose={() => setTransferDialog(null)} onSent={() => undefined} />
      ) : null}
      {transferDialog === "receive" ? (
        <CashTransferReceiveDialog session={session} onClose={() => { setTransferDialog(null); void refreshTransfers(); }} onChanged={() => void refreshTransfers()} />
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
