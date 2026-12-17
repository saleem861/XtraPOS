import { useCallback, useEffect, useRef, useState } from "react";
import { deviceHeaders } from "../api/client";
import type { DeviceSession } from "../types/setup";
import { CashTransferReceiveDialog, ReceiveIcon } from "./CashTransferDialogs";
import { BACKGROUND_HEADER } from "./waitingActivity";

/** حدث يطلقه أي استلام/رفض حتى تتحدث الإشارة فوراً دون انتظار الدورة التالية. */
export const INCOMING_CASH_CHANGED = "xtrapos-incoming-cash-changed";

const POLL_MS = 20000;

export interface IncomingCash {
  incoming: number;
  total: number;
  /** وقت إرسال أحدث مبلغ معلق. */
  latest?: string | null;
}

/** المالك (17 ديسمبر 2026): بالنقر تختفي الإشارة حتى لو بقيت مبالغ غير مستلمة، وتعود فقط عند ورود مبلغ أحدث. */
function dismissKey(session: DeviceSession) {
  return `xtrapos.incomingCash.seen.${session.deviceId}`;
}

function readSeen(session: DeviceSession): string {
  try { return window.localStorage.getItem(dismissKey(session)) ?? ""; } catch { return ""; }
}

function writeSeen(session: DeviceSession, mark: string) {
  try { window.localStorage.setItem(dismissKey(session), mark); } catch { /* تبقى في الذاكرة فقط */ }
}

/** بصمة المبالغ المعلقة: أحدث وقت إرسال، أو العدد والمجموع من برنامج فرع لا يرسل الوقت. */
export function incomingCashMark(state: IncomingCash): string {
  return state.latest || `${state.incoming}:${state.total}`;
}

export function incomingCashVisible(state: IncomingCash, seen: string): boolean {
  return state.incoming > 0 && incomingCashMark(state) !== seen;
}

function money(value: number) {
  return value.toLocaleString("en-US", { minimumFractionDigits: 0, maximumFractionDigits: 2 });
}

export function incomingCashLabel(state: IncomingCash): string {
  return state.incoming === 1
    ? `مبلغ وارد بانتظار الاستلام: ₪ ${money(state.total)}`
    : `${state.incoming} مبالغ واردة بانتظار الاستلام: ₪ ${money(state.total)}`;
}

/**
 * إشارة «مبلغ وارد» في الهيدر (طلب المالك 17 ديسمبر 2026): تظهر فقط حين ينتظر هذه النقطة تحويل مال،
 * مميزة ومتحركة، والضغط عليها يفتح نافذة الاستقبال.
 * خفيفة: طلب محلي واحد كل 20 ثانية (لا يتصل بالمركز)، يتوقف والنافذة مخفية، وبلا صلاحية التحويل يتوقف نهائياً.
 * الحركة بـ transform/opacity فقط (على بطاقة الرسوم، بلا إعادة تخطيط)، وتتوقف مع «تقليل الحركة».
 */
export function IncomingCashBadge({ session }: { session: DeviceSession }) {
  const [state, setState] = useState<IncomingCash>({ incoming: 0, total: 0 });
  const [enabled, setEnabled] = useState(true);
  const [open, setOpen] = useState(false);
  const off = useRef(false);
  const [seen, setSeen] = useState(() => readSeen(session));

  const load = useCallback(async () => {
    if (off.current) return;
    try {
      const response = await fetch("/api/cash-transfers/incoming-count", {
        headers: { ...deviceHeaders(session), [BACKGROUND_HEADER]: "1" },
      });
      // بلا صلاحية «تحويل المال»، أو برنامج فرع أقدم بلا هذا المسار: لا إشارة ولا طلبات أخرى.
      if (response.status === 401 || response.status === 403 || response.status === 404) {
        off.current = true;
        setEnabled(false);
        setState({ incoming: 0, total: 0 });
        return;
      }
      if (!response.ok) return;
      const body = await response.json() as Partial<IncomingCash>;
      setState({ incoming: Number(body.incoming) || 0, total: Number(body.total) || 0, latest: typeof body.latest === "string" ? body.latest : null });
    } catch {
      // انقطاع مؤقت: تبقى آخر حالة معروفة.
    }
  }, [session]);

  useEffect(() => {
    if (!enabled) return;
    let stopped = false;
    const tick = () => { if (!stopped && !document.hidden) void load(); };
    tick();
    const timer = window.setInterval(tick, POLL_MS);
    document.addEventListener("visibilitychange", tick);
    window.addEventListener(INCOMING_CASH_CHANGED, tick);
    return () => {
      stopped = true;
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange", tick);
      window.removeEventListener(INCOMING_CASH_CHANGED, tick);
    };
  }, [enabled, load]);

  if (!enabled) return null;
  const label = incomingCashLabel(state);
  return (
    <>
      {incomingCashVisible(state, seen) ? (
        <button
          className="incoming-cash"
          type="button"
          title={label}
          aria-label={label}
          onClick={() => {
            const mark = incomingCashMark(state);
            writeSeen(session, mark);
            setSeen(mark);
            setOpen(true);
          }}
        >
          <span className="incoming-cash-icon" aria-hidden="true"><ReceiveIcon /></span>
          <span className="incoming-cash-text">وارد ₪ {money(state.total)}</span>
          {state.incoming > 1 ? <b className="incoming-cash-count" aria-hidden="true">{state.incoming}</b> : null}
        </button>
      ) : null}
      {open ? (
        <CashTransferReceiveDialog
          session={session}
          onClose={() => { setOpen(false); void load(); }}
          onChanged={() => void load()}
        />
      ) : null}
    </>
  );
}
