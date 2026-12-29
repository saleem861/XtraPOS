import { CalendarClock, CircleCheck, Fingerprint, Smartphone, X } from "lucide-react";
import { useEffect, useLayoutEffect, useMemo, useRef, useState, type MouseEvent } from "react";
import { createPortal } from "react-dom";
import { createAttendanceClient } from "../api/attendance";
import { clock12 } from "../attendance/attendanceRules";
import { requestPunch } from "../attendance/punchNow";
import { isPhoneUi } from "../centralHost/mobile";
import type { DeviceSession } from "../types/setup";
import { ATTENDANCE_CHANGED } from "./AttendanceCard";
import { inBackground } from "./waitingActivity";
import "./attendance.css";

const HIDE_MS = 30_000;
const DONE_MS = 5000;
const POLL_MS = 3000;
const WAIT_MS = 3 * 60_000;
/** من حضر أو تجاهل أو أُعفي: لا يُسأل الخادم عنه مع كل فاتورة. */
const QUIET_MS = 30 * 60_000;

type Step = "hidden" | "notice" | "sending" | "waiting" | "late" | "nophone" | "failed" | "done";

/**
 * من بدأ البيع ولم يسجل حضوره (المالك 29 ديسمبر 2026): بطاقة صغيرة لا توقف البيع ولا تأخذ المؤشر من حقل الصنف.
 * «تجاهل» يخفيها بقية اليوم، وإن تُركت تختفي وحدها وتعود مع البيعة التالية. أي خطأ في الاتصال: لا يظهر شيء.
 */
export function SaleAttendanceNotice({ session, userId, selling }: { session: DeviceSession; userId: string; selling: boolean }) {
  const client = useMemo(() => createAttendanceClient(session), [session]);
  const [step, setStep] = useState<Step>("hidden");
  const [inAt, setInAt] = useState("");
  const quietKey = `xtrapos.attendance.quiet.${session.deviceId}.${userId}`;
  const stepRef = useRef(step);
  stepRef.current = step;

  function quiet() {
    try { localStorage.setItem(quietKey, String(Date.now() + QUIET_MS)); } catch { /* يُسأل الخادم مرة أخرى فقط */ }
  }

  useEffect(() => {
    if (!selling || stepRef.current !== "hidden") return;
    try { if (Number(localStorage.getItem(quietKey) ?? 0) > Date.now()) return; } catch { /* لا تخزين */ }
    let active = true;
    inBackground(() => client.saleStarted()).then((answer) => {
      if (answer?.show === false) quiet();
      if (active && answer?.show === true) setStep("notice");
    }, () => undefined);
    return () => { active = false; };
  }, [selling, client, quietKey]);

  // سجّل من هذا الجهاز نفسه (بيع من الجوال).
  useEffect(() => {
    const changed = () => { if (stepRef.current !== "hidden") { quiet(); setStep("hidden"); } };
    window.addEventListener(ATTENDANCE_CHANGED, changed);
    return () => window.removeEventListener(ATTENDANCE_CHANGED, changed);
  }, [quietKey]);

  const passive = step === "notice" || step === "nophone" || step === "late" || step === "failed";
  useEffect(() => {
    if (!passive && step !== "done") return;
    const timer = window.setTimeout(() => setStep("hidden"), step === "done" ? DONE_MS : HIDE_MS);
    return () => window.clearTimeout(timer);
  }, [passive, step]);

  // حتى يبصم على جواله. ويُسأل أيضاً والبطاقة ظاهرة: قد يضغط إشعار الجوال مباشرة.
  const watching = step === "waiting" || step === "notice";
  useEffect(() => {
    if (!watching) return;
    const since = Date.now();
    let active = true;
    const timer = window.setInterval(() => {
      if (step === "waiting" && Date.now() - since > WAIT_MS) { setStep("late"); return; }
      inBackground(() => client.saleCheck()).then((answer) => {
        if (!active || answer?.present !== true) return;
        quiet();
        setInAt(answer.inAt ?? "");
        setStep("done");
      }, () => undefined);
    }, POLL_MS);
    return () => { active = false; window.clearInterval(timer); };
  }, [watching, step, client, quietKey]);

  // فوق «إتمام البيع» دائماً، لا عليه: مكانه يتغير مع التصغير والشاشة.
  const [bottom, setBottom] = useState<number>();
  const shown = step !== "hidden";
  useLayoutEffect(() => {
    if (!shown || isPhoneUi()) return;
    const place = () => {
      const pay = document.querySelector(".pos-commit")?.getBoundingClientRect();
      setBottom(pay && pay.top > window.innerHeight / 2 ? Math.round(window.innerHeight - pay.top + 12) : undefined);
    };
    place();
    window.addEventListener("resize", place);
    return () => window.removeEventListener("resize", place);
  }, [shown]);

  async function ask() {
    if (isPhoneUi()) { requestPunch(); return; }
    setStep("sending");
    try {
      setStep((await inBackground(() => client.askPhone())).phones > 0 ? "waiting" : "nophone");
    } catch {
      setStep("failed");
    }
  }

  function ignore() {
    quiet();
    setStep("hidden");
    inBackground(() => client.saleDismiss()).catch(() => undefined);
  }

  if (step === "hidden") return null;
  // قارئ الباركود يكتب في حقل الصنف: الضغط هنا لا ينقل المؤشر منه.
  const keep = (event: MouseEvent) => event.preventDefault();
  const [icon, title, text] = step === "done" ? [<CircleCheck key="i" />, "تم تسجيل حضورك", inAt ? `الساعة ${clock12(inAt, "Asia/Hebron")}` : ""]
    : step === "waiting" ? [<Smartphone key="i" />, "ابصم على جوالك", "وصل الإشعار إلى جوالك. اضغط عليه ثم ابصم، وأكمل البيع عادي."]
      : step === "nophone" ? [<Smartphone key="i" />, "جوالك لا يستقبل التنبيهات بعد", "افتح البرنامج على جوالك، وسجّل من بطاقة «دوامي»، وفعّل التنبيه منها."]
        : step === "late" ? [<Smartphone key="i" />, "لم تصل البصمة بعد", "أرسل الإشعار مرة أخرى، أو سجّل من بطاقة «دوامي» على جوالك."]
          : step === "failed" ? [<Smartphone key="i" />, "تعذر إرسال الإشعار", "جرّب مرة أخرى، أو سجّل من بطاقة «دوامي» على جوالك."]
            : [<CalendarClock key="i" />, "لم تسجّل حضورك اليوم", "البيع مستمر كالمعتاد."];
  return createPortal(
    <aside className="sale-attendance" data-step={step} role="status" dir="rtl" aria-label="تنبيه الحضور" style={bottom === undefined ? undefined : { bottom }} onMouseDown={keep}>
      <span className="sale-attendance-icon" aria-hidden="true">{icon}</span>
      <div className="sale-attendance-text"><strong>{title}</strong>{text ? <span>{text}</span> : null}</div>
      {step === "done" ? null : (
        <div className="sale-attendance-actions">
          {step === "waiting" || step === "nophone" ? null : (
            <button type="button" className="is-main" tabIndex={-1} disabled={step === "sending"} onClick={() => void ask()}>
              <Fingerprint aria-hidden="true" />{step === "sending" ? "جاري الإرسال…" : step === "notice" ? "سجّل حضوري" : "إرسال مرة أخرى"}
            </button>
          )}
          {step === "waiting" ? <button type="button" tabIndex={-1} onClick={() => setStep("hidden")}>إخفاء</button>
            : <button type="button" tabIndex={-1} onClick={ignore}><X aria-hidden="true" />تجاهل</button>}
        </div>
      )}
    </aside>,
    document.body,
  );
}
