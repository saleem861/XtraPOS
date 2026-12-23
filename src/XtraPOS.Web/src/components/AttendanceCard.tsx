import { CalendarClock, CircleCheck, LogIn, LogOut } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { AttendanceError, createAttendanceClient, type AttendanceClient, type AttendancePeriod, type MyAttendance, type PunchInput, type RequestKind } from "../api/attendance";
import { clock12, dayIn, duration, hoursText, isOn } from "../attendance/attendanceRules";
import type { DeviceSession } from "../types/setup";
import { AttendanceConfirmDialog, ForgotDialog, PreviousShiftDialog } from "./AttendanceDialogs";
import "./attendance.css";

const messageOf = (failure: unknown, fallback: string) => (failure instanceof Error && failure.message ? failure.message : fallback);

export interface MyAttendanceState {
  client: AttendanceClient;
  /** null: لم تُحمَّل بعد أو غير متاحة. */
  mine: MyAttendance | null;
  error: string;
  /** وقت الخادم الآن (ساعة الجهاز لا يُعتمد عليها إلا لقياس ما مضى). */
  serverNow: () => number;
  apply: (next: MyAttendance) => void;
  load: () => Promise<void>;
}

/** حالة «دوامي» لبطاقة الواجهة. خادم قديم بلا الدوام (404 أو رد آخر): لا بطاقة ولا رسالة. */
export function useMyAttendance(session: DeviceSession): MyAttendanceState {
  const client = useMemo(() => createAttendanceClient(session), [session]);
  const [mine, setMine] = useState<MyAttendance | null>(null);
  const [error, setError] = useState("");
  const skew = useRef(0);

  const apply = useCallback((next: MyAttendance) => {
    skew.current = Date.parse(next.now) - Date.now();
    setMine(next);
    setError("");
  }, []);
  const load = useCallback(async () => {
    try {
      const next = await client.mine();
      if (next?.settings) apply(next);
    } catch (failure) {
      if (failure instanceof AttendanceError && failure.status !== 404) setError(failure.message);
    }
  }, [client, apply]);
  const serverNow = useCallback(() => Date.now() + skew.current, []);

  useEffect(() => {
    void load();
    // عند العودة إلى التطبيق: قد يكون سجّل من جهاز آخر أو بدأ يوم جديد.
    const back = () => { if (document.visibilityState === "visible") void load(); };
    document.addEventListener("visibilitychange", back);
    return () => document.removeEventListener("visibilitychange", back);
  }, [load]);

  return { client, mine, error, serverNow, apply, load };
}

interface Notice { text: string; kind: "ok" | "error" }

/** بطاقة «دوامي» (المالك 23 ديسمبر 2026): الحالة وزر واحد للحضور أو الانصراف، بلا نوافذ ولا أسئلة افتراضياً. */
export function AttendanceCard({ attendance, onLog }: { attendance: MyAttendanceState; onLog: () => void }) {
  const { client, mine, error, serverNow, apply, load } = attendance;
  const [now, setNow] = useState(serverNow);
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState<Notice | null>(null);
  const [forgot, setForgot] = useState<RequestKind | "" | null>(null);
  const [previous, setPrevious] = useState<{ inAt: string; workDate: string } | null>(null);
  const [confirming, setConfirming] = useState(false);
  // المعرّف يبقى حتى يصل رد: إعادة الضغط بعد انقطاع لا تُسجَّل حركتين.
  const pending = useRef<{ action: string; key: string } | null>(null);
  const running = useRef(false);

  const day = mine ? dayIn(now, mine.timeZone) : "";
  useEffect(() => {
    setNow(serverNow());
    const timer = window.setInterval(() => setNow(serverNow()), 20000);
    return () => window.clearInterval(timer);
  }, [serverNow, mine]);
  // بدأ يوم جديد والشاشة مفتوحة.
  useEffect(() => {
    if (mine && day > mine.today) void load();
  }, [mine, day, load]);
  useEffect(() => {
    if (notice?.kind !== "ok") return;
    const timer = window.setTimeout(() => setNotice(null), 6000);
    return () => window.clearTimeout(timer);
  }, [notice]);

  if (!mine) {
    return error ? (
      <article className="attendance-card is-offline" data-screen="home.attendance">
        <div className="attendance-card-head"><span className="attendance-card-icon" aria-hidden="true"><CalendarClock /></span><h2>دوامي</h2></div>
        <p>{error}</p>
        <footer><button type="button" onClick={() => void load()}>إعادة المحاولة</button></footer>
      </article>
    ) : null;
  }
  if (!mine.enabled) return null;

  const { settings, timeZone, current, finished } = mine;
  const action = current ? "out" : "in";
  const canForgot = isOn(settings, "forgotRequests") || isOn(settings, "fixRequests");
  const done = mine.state === "done";
  const canPunch = !done || isOn(settings, "multiplePeriods");
  const decided = mine.requests.filter((request) => !request.seenAt && (request.status === "Approved" || request.status === "Rejected"));
  const waiting = mine.requests.filter((request) => request.status === "Pending").length;

  async function punch(extra: Partial<PunchInput> = {}) {
    // ضغطات متتابعة قبل أن يُعطَّل الزر: الأولى فقط.
    if (running.current) return;
    running.current = true;
    if (pending.current?.action !== action) pending.current = { action, key: crypto.randomUUID() };
    setBusy(true);
    setNotice(null);
    try {
      const next = await client.punch({ action, key: pending.current.key, ...extra });
      pending.current = null;
      setPrevious(null);
      apply(next);
      const last = next.finished.at(-1);
      setNotice({
        kind: "ok",
        text: extra.previous === "stillWorking" ? "أنت على رأس العمل."
          : action === "in" ? `تم تسجيل حضورك ${next.current ? clock12(next.current.inAt, timeZone) : ""}`
            : `تم تسجيل انصرافك ${last?.outAt ? clock12(last.outAt, timeZone) : ""}`,
      });
    } catch (failure) {
      const known = failure instanceof AttendanceError ? failure : null;
      if (known?.status) pending.current = null;
      if (known?.status === 409 && known.details?.inAt && known.details.workDate) {
        setPrevious({ inAt: known.details.inAt, workDate: known.details.workDate });
      } else if (extra.previous) {
        throw failure;
      } else {
        // قد يكون سجّل من جهاز آخر: تُقرأ الحالة الفعلية ويبقى سبب الرفض ظاهراً.
        if (known?.status === 409) await load();
        setNotice({ kind: "error", text: known?.status === 0 ? `${known.message} اضغط مرة أخرى، ولن تُسجَّل الحركة مرتين.` : messageOf(failure, "تعذر التسجيل.") });
      }
    } finally {
      running.current = false;
      setBusy(false);
    }
  }

  function press() {
    if (action === "in" && mine!.previous) setPrevious(mine!.previous);
    else if (isOn(settings, "confirmPunch")) setConfirming(true);
    else void punch();
  }

  return (
    <article className={`attendance-card is-${mine.state}`} data-screen="home.attendance" aria-label="دوامي">
      <div className="attendance-card-head">
        <span className="attendance-card-icon" aria-hidden="true"><CalendarClock /></span>
        <h2>دوامي</h2>
        <span className="attendance-state" data-state={mine.state}>
          {done ? <CircleCheck aria-hidden="true" /> : <i aria-hidden="true" />}
          {mine.state === "working" ? "على رأس العمل" : done ? "انتهى دوامك" : "لم تسجل حضورك بعد"}
        </span>
      </div>

      {current ? <WorkingFacts period={current} timeZone={timeZone} now={isOn(settings, "liveDuration") ? now : null} /> : null}
      {done ? (
        <dl className="attendance-facts">
          <div><dt>الحضور</dt><dd>{clock12(finished[0].inAt, timeZone)}</dd></div>
          <div><dt>الانصراف</dt><dd>{clock12(finished.at(-1)!.outAt!, timeZone)}</dd></div>
          <div><dt>إجمالي الدوام</dt><dd>{hoursText(finished.reduce((total, period) => total + (period.minutes ?? 0), 0))}</dd></div>
        </dl>
      ) : null}

      {canPunch ? (
        <button type="button" className={`attendance-punch is-${action}`} disabled={busy} onClick={press}>
          {action === "in" ? <LogIn aria-hidden="true" /> : <LogOut aria-hidden="true" />}
          {busy ? "جاري التسجيل…" : action === "out" ? "تسجيل الانصراف" : done ? "تسجيل حضور جديد" : "تسجيل الحضور"}
        </button>
      ) : null}

      {notice ? <p className={`attendance-notice is-${notice.kind}`} role={notice.kind === "ok" ? "status" : "alert"}>{notice.text}</p> : null}
      {decided.length ? (
        <button type="button" className={`attendance-notice is-link ${decided[0].status === "Rejected" ? "is-error" : "is-ok"}`} onClick={onLog}>
          {decided.length > 1 ? `وصل الرد على ${decided.length} من طلباتك` : decided[0].status === "Approved" ? "تمت الموافقة على طلبك" : "رُفض طلبك. اضغط لمعرفة السبب"}
        </button>
      ) : waiting ? <p className="attendance-waiting">{waiting === 1 ? "لديك طلب بانتظار الموافقة" : `لديك ${waiting} طلبات بانتظار الموافقة`}</p> : null}

      <footer>
        {canForgot && !done ? <button type="button" onClick={() => setForgot("")}>نسيت التسجيل؟</button> : null}
        <button type="button" onClick={onLog}>سجل دوامي</button>
        {canForgot && done ? <button type="button" onClick={() => setForgot(isOn(settings, "fixRequests") ? "Fix" : "")}>طلب تصحيح</button> : null}
      </footer>

      {confirming ? (
        <AttendanceConfirmDialog
          title={action === "in" ? "تسجيل الحضور الآن؟" : "تسجيل الانصراف الآن؟"}
          onCancel={() => setConfirming(false)}
          onConfirm={() => { setConfirming(false); void punch(); }}
        />
      ) : null}
      {forgot !== null ? (
        <ForgotDialog
          mine={mine}
          initialKind={forgot}
          onCancel={() => setForgot(null)}
          onSubmit={async (input) => {
            const next = await client.request(input);
            apply(next);
            setForgot(null);
            setNotice({ kind: "ok", text: isOn(settings, "requireApproval") ? "أُرسل طلبك إلى المسؤول." : "حُفظ التصحيح." });
          }}
        />
      ) : null}
      {previous ? (
        <PreviousShiftDialog
          previous={previous}
          timeZone={timeZone}
          canContinue={isOn(settings, "overnight") || previous.workDate === mine.today}
          onCancel={() => setPrevious(null)}
          onChoose={punch}
        />
      ) : null}
    </article>
  );
}

function WorkingFacts({ period, timeZone, now }: { period: AttendancePeriod; timeZone: string; now: number | null }) {
  const minutes = now === null ? 0 : Math.max(0, Math.floor((now - Date.parse(period.inAt)) / 60000));
  return (
    <dl className="attendance-facts">
      <div><dt>وقت الحضور</dt><dd>{clock12(period.inAt, timeZone)}</dd></div>
      {now !== null ? <div><dt>مدة الدوام حتى الآن</dt><dd>{duration(minutes)}</dd></div> : null}
    </dl>
  );
}
