import { BellRing, CalendarClock, CircleCheck, Coffee, Fingerprint, TriangleAlert, X } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { AttendanceError, createAttendanceClient, type AttendanceClient, type AttendancePeriod, type MyAttendance, type PasskeyOptions, type PunchInput, type PunchProof, type RequestKind } from "../api/attendance";
import { formatDistance, type GeoPoint } from "../api/branchLocations";
import { clock, clock12, dayIn, daysText, duration, hoursText, isOn, monthTitle, startPending } from "../attendance/attendanceRules";
import { rememberLeaving, shouldEnter } from "../attendance/autoPunch";
import { offlinePunches, type OfflinePunches } from "../attendance/offlinePunches";
import { linkPhone, phoneAlertState } from "../attendance/phoneAlerts";
import { confirmFingerprint, FingerprintError } from "../attendance/punchFingerprint";
import { proofSteps, punchPosition, silentProof } from "../attendance/punchProof";
import type { DeviceSession } from "../types/setup";
import { AttendanceConfirmDialog, ForgotDialog, PreviousShiftDialog } from "./AttendanceDialogs";
import { AttendanceProofDialog } from "./AttendanceProofDialog";
import { AttendanceSlider } from "./AttendanceSlider";
import "./attendance.css";
import { inBackground } from "./waitingActivity";

/** سُجّل الحضور من نافذة أخرى في البرنامج نفسه: تُقرأ الحالة من جديد. */
export const ATTENDANCE_CHANGED = "xtrapos-attendance-changed";

const messageOf = (failure: unknown, fallback: string) => (failure instanceof Error && failure.message ? failure.message : fallback);

export interface MyAttendanceState {
  session: DeviceSession;
  client: AttendanceClient;
  /** لكل موظف على هذا الجهاز. */
  owner: string;
  offline: OfflinePunches;
  /** سبب رفض حركة وصلت بعد عودة الاتصال. */
  refused: string;
  /** null: لم تُحمَّل بعد أو غير متاحة. */
  mine: MyAttendance | null;
  error: string;
  /** وقت الخادم الآن (ساعة الجهاز لا يُعتمد عليها إلا لقياس ما مضى). */
  serverNow: () => number;
  apply: (next: MyAttendance) => void;
  load: () => Promise<void>;
}

/** حالة «دوامي» لبطاقة الواجهة. خادم قديم بلا الدوام (404 أو رد آخر): لا بطاقة ولا رسالة. */
export function useMyAttendance(session: DeviceSession, userId = ""): MyAttendanceState {
  const owner = `${session.deviceId}.${userId}`;
  const offline = useMemo(() => offlinePunches(owner), [owner]);
  const [refused, setRefused] = useState("");
  const client = useMemo(() => createAttendanceClient(session), [session]);
  const [mine, setMine] = useState<MyAttendance | null>(null);
  const [error, setError] = useState("");
  const skew = useRef(0);

  const apply = useCallback((next: MyAttendance) => {
    skew.current = Date.parse(next.now) - Date.now();
    setMine(next);
    setError("");
    offline.remember(next, skew.current);
    rememberLeaving(session, next);
  }, [offline, session]);
  const load = useCallback(async () => {
    try {
      if (offline.waiting()) setRefused((await offline.send(client)) ?? "");
      const next = await inBackground(() => client.mine());
      if (next?.settings) apply(next);
    } catch (failure) {
      if (!(failure instanceof AttendanceError) || failure.status === 404) return;
      const known = failure.status === 0 ? offline.recall() : null;
      if (known) {
        skew.current = known.skew;
        setMine((current) => current ?? known.mine);
      } else setError(failure.message);
    }
  }, [client, apply, offline]);
  const serverNow = useCallback(() => Date.now() + skew.current, []);

  useEffect(() => {
    void load();
    // عند العودة إلى التطبيق: قد يكون سجّل من جهاز آخر أو بدأ يوم جديد.
    const back = () => { if (document.visibilityState === "visible") void load(); };
    document.addEventListener("visibilitychange", back);
    window.addEventListener("online", back);
    window.addEventListener(ATTENDANCE_CHANGED, back);
    return () => {
      document.removeEventListener("visibilitychange", back);
      window.removeEventListener("online", back);
      window.removeEventListener(ATTENDANCE_CHANGED, back);
    };
  }, [load]);

  return { session, client, owner, offline, refused, mine, error, serverNow, apply, load };
}

interface Notice { text: string; kind: "ok" | "error" | "outside"; renew?: boolean; ask?: boolean }

/** خارج نطاق الفرع: سُجّلت الحركة، والتنبيه يبقى ظاهراً حتى يغلقه الموظف. */
const recorded = (text: string, next: MyAttendance): Notice => (next.outsideMeters == null ? { kind: "ok", text }
  : { kind: "outside", text: `${text}، لكنك خارج الفرع بنحو ${formatDistance(next.outsideMeters)}. يظهر ذلك للمسؤول.` });

interface PunchOptions { renew?: boolean; proof?: PunchProof; /** الخطأ يظهر داخل النافذة المفتوحة. */ inDialog?: boolean; /** طلب تلقائي: إلغاء البصمة لا يُعرض خطأً. */ quiet?: boolean }

/** بطاقة «دوامي» (المالك 23 ديسمبر 2026): الحالة وسحبة واحدة للحضور أو الانصراف، بلا نوافذ ولا أسئلة افتراضياً. */
/** direct: فُتحت من إشعار الجوال، فالبصمة تُطلب فوراً وبزر واحد بدل السحب. */
export function AttendanceCard({ attendance, onLog, direct = false }: { attendance: MyAttendanceState; onLog: () => void; direct?: boolean }) {
  const { session, client, owner, offline, refused, mine, error, serverNow, apply, load } = attendance;
  const [now, setNow] = useState(serverNow);
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState<Notice | null>(null);
  const [forgot, setForgot] = useState<RequestKind | "" | null>(null);
  const [previous, setPrevious] = useState<{ inAt: string; workDate: string } | null>(null);
  const [confirming, setConfirming] = useState(false);
  const [proving, setProving] = useState<Partial<PunchInput> | null>(null);
  const [asking, setAsking] = useState(false);
  const position = useRef<Promise<GeoPoint | null> | null>(null);
  const entered = useRef(false);
  // المعرّف يبقى حتى يصل رد: إعادة السحب بعد انقطاع لا تُسجَّل حركتين.
  const pending = useRef<{ action: string; key: string } | null>(null);
  const running = useRef(false);
  const passkey = useRef<Promise<PasskeyOptions> | null>(null);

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

  // «تسجيل الحضور تلقائياً عند دخول التطبيق»: مرة واحدة لكل فتح، وبلا سؤال.
  useEffect(() => {
    if (!mine || entered.current) return;
    entered.current = true;
    if (!shouldEnter(mine)) return;
    void (async () => {
      const place = await punchPosition(mine);
      const next = await client.punch({ action: "in", key: crypto.randomUUID(), auto: true, proof: silentProof(mine, place) }).catch(() => null);
      if (!next) return;
      apply(next);
      if (next.current) setNotice(recorded(`تم تسجيل حضورك ${clock12(next.current.inAt, next.timeZone)}`, next));
    })();
  }, [mine, client, apply]);

  // ضغط الموظف الإشعار: تظهر البصمة وحدها إن كانت مفعّلة له على هذا الجوال، وإلا فالزر. رفض المتصفح لها بلا ضغطة ليس خطأ.
  const opened = useRef(false);
  const begin = useRef<() => void>(() => undefined);
  useEffect(() => {
    if (!direct || !mine || opened.current) return;
    opened.current = true;
    if (mine.enabled && mine.state === "none") begin.current();
  }, [direct, mine]);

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
  const onBreak = isOn(settings, "breaks") && !!current?.breakSince;
  const unsent = offline.waiting();
  const canPunch = !done || isOn(settings, "multiplePeriods");
  // خادم أقدم بلا هذا الخيار: الإشعار يعمل كما كان.
  const decided = settings.resultNotice?.on === false ? [] : mine.requests.filter((request) => !request.seenAt && (request.status === "Approved" || request.status === "Rejected"));
  // الطلب المرفوض كان يفتح الدوام: يُقال للموظف ما الذي بقي منه.
  const refusedIn = decided.length === 1 && decided[0].status === "Rejected" && (decided[0].kind === "In" || decided[0].kind === "Both") ? decided[0] : null;
  const kept = refusedIn?.attendanceId ? [...(current ? [current] : []), ...finished].find((period) => period.id === refusedIn.attendanceId) : undefined;
  const rejection = kept ? `رُفض وقت الحضور الذي طلبته، وحضورك محسوب من ${clock12(kept.inAt, timeZone)}. اضغط لمعرفة السبب`
    : refusedIn?.workDate === mine.today && mine.state === "none" ? "رُفض طلب حضورك. اسحب لتسجيل حضورك، أو اضغط لمعرفة السبب"
      : "رُفض طلبك. اضغط لمعرفة السبب";
  const waiting = mine.requests.filter((request) => request.status === "Pending").length;

  /** يُطلب التحدي مع بداية السحب حتى تظهر البصمة فور انتهائه. */
  function prepare() {
    if (running.current) return;
    position.current = punchPosition(mine!);
    if (!isOn(settings, "fingerprint")) return;
    passkey.current = client.passkey();
    passkey.current.catch(() => undefined);
  }

  async function punch(extra: Partial<PunchInput> = {}, { renew = false, proof: given, inDialog = false, quiet = false }: PunchOptions = {}) {
    // سحبات متتابعة قبل أن يصل الرد: الأولى فقط.
    if (running.current) return;
    running.current = true;
    if (pending.current?.action !== action) pending.current = { action, key: crypto.randomUUID() };
    setBusy(true);
    setNotice(null);
    try {
      let proof;
      if (isOn(settings, "fingerprint")) {
        const options = await (passkey.current ?? client.passkey());
        passkey.current = null;
        proof = await confirmFingerprint(session, options, renew);
      }
      const collected = { ...silentProof(mine!, await (position.current ?? punchPosition(mine!))), ...given };
      const next = await client.punch({ action, key: pending.current.key, ...extra, ...(proof ? { passkey: proof } : {}), ...(Object.keys(collected).length ? { proof: collected } : {}) });
      pending.current = null;
      setPrevious(null);
      setProving(null);
      apply(next);
      // الانصراف بعد منتصف الليل يُحسب على يوم الحضور، فلا يظهر ضمن دوام اليوم.
      const last = [...next.periods, ...next.finished].find((period) => period.id === current?.id);
      setNotice(recorded(extra.previous === "stillWorking" ? "أنت على رأس العمل"
        : action === "in" ? `تم تسجيل حضورك ${next.current ? clock12(next.current.inAt, timeZone) : ""}`
          : `تم تسجيل انصرافك ${clock12(last?.outAt ?? next.now, timeZone)}`, next));
    } catch (failure) {
      passkey.current = null;
      const known = failure instanceof AttendanceError ? failure : null;
      if (known?.status) pending.current = null;
      if (known?.status === 0 && isOn(settings, "offline") && !extra.previous) {
        apply(offline.keep(mine!, { action, key: pending.current!.key }, serverNow()));
        pending.current = null;
        setProving(null);
        return;
      }
      if (known?.status === 409 && known.details?.inAt && known.details.workDate) {
        setProving(null);
        setPrevious({ inAt: known.details.inAt, workDate: known.details.workDate });
      } else if (inDialog) {
        // رمز أعاد المسؤول تعيينه: تُقرأ الحالة ليختار الموظف رمزاً جديداً.
        if (known?.details?.newPin) await load();
        throw failure;
      } else {
        // قد يكون سجّل من جهاز آخر: تُقرأ الحالة الفعلية ويبقى سبب الرفض ظاهراً.
        if (known?.status === 409) await load();
        if (!(quiet && failure instanceof FingerprintError)) setNotice({
          kind: "error",
          text: known?.status === 0 ? `${known.message} اسحب مرة أخرى، ولن تُسجَّل الحركة مرتين.` : messageOf(failure, "تعذر التسجيل."),
          renew: failure instanceof FingerprintError || known?.details?.fingerprint === true,
          ask: known?.details?.canAsk === true,
        });
      }
    } finally {
      position.current = null;
      running.current = false;
      setBusy(false);
    }
  }

  /** بعد السحب والأسئلة إن وُجدت: نافذة التحقق إن فعّلتها الإدارة، وإلا التسجيل مباشرة. */
  function record(extra: Partial<PunchInput> = {}) {
    if (!proofSteps(mine!, action).length) { void punch(extra); return; }
    passkey.current = null;
    setProving(extra);
  }

  async function answerPrevious(extra: Partial<PunchInput>) {
    if (!proofSteps(mine!, "in").length) return punch(extra, { inDialog: true });
    setPrevious(null);
    setProving(extra);
  }

  async function rest() {
    if (running.current) return;
    running.current = true;
    setBusy(true);
    setNotice(null);
    try {
      apply(await client.punch({ action: onBreak ? "resume" : "break", key: crypto.randomUUID() }));
      setNotice({ kind: "ok", text: onBreak ? "انتهت الاستراحة." : "بدأت الاستراحة." });
    } catch (failure) {
      setNotice({ kind: "error", text: messageOf(failure, "تعذر التسجيل.") });
    } finally {
      running.current = false;
      setBusy(false);
    }
  }

  function swiped() {
    const asksFirst = (action === "in" && mine!.previous) || isOn(settings, "confirmPunch");
    // قد يطول التفكير في السؤال فتنتهي مهلة التحدي: يُطلب جديد عند الجواب.
    if (asksFirst) passkey.current = null;
    if (action === "in" && mine!.previous) setPrevious(mine!.previous);
    else if (asksFirst) setConfirming(true);
    else record();
  }

  begin.current = () => {
    if (!isOn(settings, "fingerprint") || mine!.previous || isOn(settings, "confirmPunch") || proofSteps(mine!, "in").length) return;
    void client.passkey().then((options) => {
      if (!options.available || !options.enabled || running.current) return;
      position.current = punchPosition(mine!);
      passkey.current = Promise.resolve(options);
      void punch({}, { quiet: true });
    }, () => undefined);
  };

  return (
    <article className={`attendance-card is-${mine.state}`} data-screen={direct ? undefined : "home.attendance"} aria-label="دوامي">
      <div className="attendance-card-head">
        <span className="attendance-card-icon" aria-hidden="true"><CalendarClock /></span>
        <h2>دوامي</h2>
        <span className="attendance-state" data-state={onBreak ? "break" : mine.state}>
          {done ? <CircleCheck aria-hidden="true" /> : <i aria-hidden="true" />}
          {onBreak ? "في استراحة" : mine.state === "working" ? "على رأس العمل" : done ? "انتهى دوامك" : "لم تسجل حضورك بعد"}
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

      {direct && action === "in" && canPunch ? (
        <button type="button" className="punch-now-button" disabled={busy} onClick={() => { prepare(); swiped(); }}>
          <Fingerprint aria-hidden="true" />{busy ? "جاري التسجيل…" : "ابصم لتسجيل حضورك"}
        </button>
      ) : canPunch && !direct ? (
        <AttendanceSlider
          key={action}
          direction={action === "in" ? "left" : "right"}
          label={action === "out" ? "اسحب لتسجيل الانصراف" : done ? "اسحب لتسجيل حضور جديد" : "اسحب لتسجيل الحضور"}
          busy={busy}
          busyLabel="جاري التسجيل…"
          onStart={prepare}
          onComplete={swiped}
        />
      ) : null}

      {notice ? <p className={`attendance-notice is-${notice.kind}`} role={notice.kind === "ok" ? "status" : "alert"}>{notice.kind === "outside" ? <TriangleAlert aria-hidden="true" /> : null}<span>{notice.text}</span>
        {notice.kind === "outside" ? <button type="button" className="cash-errors-link" onClick={() => setNotice(null)}>حسناً</button> : null}
        {notice.renew ? <button type="button" className="cash-errors-link" disabled={busy} onClick={() => void punch({}, { renew: true })}>تفعيل البصمة من جديد</button> : null}
        {notice.ask ? <button type="button" className="cash-errors-link" onClick={() => setAsking(true)}>إرسال طلب إلى المسؤول</button> : null}
      </p> : null}
      {unsent ? <p className="attendance-notice is-waiting" role="status">حُفظ تسجيلك على هذا الجهاز وسيُرسل عند عودة الاتصال، ثم يعتمده المسؤول.</p> : null}
      {refused ? <p className="attendance-notice is-error" role="alert">لم يُقبل تسجيل دون اتصال: {refused}</p> : null}
      {direct ? null : <PhoneAlerts mine={mine} client={client} owner={owner} />}
      <Reminder mine={mine} now={now} />
      <MonthSummary mine={mine} owner={owner} />
      {decided.length ? (
        <button type="button" className={`attendance-notice is-link ${decided[0].status === "Rejected" ? "is-error" : "is-ok"}`} onClick={onLog}>
          {decided.length > 1 ? `وصل الرد على ${decided.length} من طلباتك` : decided[0].status === "Approved" ? "تمت الموافقة على طلبك" : rejection}
        </button>
      ) : waiting ? <p className="attendance-waiting">{waiting === 1 ? "لديك طلب بانتظار الموافقة" : `لديك ${waiting} طلبات بانتظار الموافقة`}</p> : null}

      <footer>
        {current && isOn(settings, "breaks") ? <button type="button" className="is-break" disabled={busy} onClick={() => void rest()}><Coffee aria-hidden="true" />{onBreak ? "إنهاء الاستراحة" : "استراحة"}</button> : null}
        {canForgot && !done ? <button type="button" onClick={() => setForgot("")}>نسيت التسجيل؟</button> : null}
        {direct ? null : <button type="button" onClick={onLog}>سجل دوامي</button>}
        {canForgot && done ? <button type="button" onClick={() => setForgot(isOn(settings, "fixRequests") ? "Fix" : "")}>طلب تصحيح</button> : null}
      </footer>

      {confirming ? (
        <AttendanceConfirmDialog
          title={action === "in" ? "تسجيل الحضور الآن؟" : "تسجيل الانصراف الآن؟"}
          onCancel={() => setConfirming(false)}
          onConfirm={() => { setConfirming(false); record(); }}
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
            setNotice({ kind: "ok", text: next.current && startPending(next.current) ? "أُرسل طلبك، وأنت الآن على رأس العمل." : isOn(settings, "requireApproval") ? "أُرسل طلبك إلى المسؤول." : "حُفظ التصحيح." });
          }}
        />
      ) : null}
      {previous ? (
        <PreviousShiftDialog
          previous={previous}
          timeZone={timeZone}
          canContinue={isOn(settings, "overnight") || previous.workDate === mine.today}
          onCancel={() => setPrevious(null)}
          onChoose={answerPrevious}
        />
      ) : null}
      {proving ? (
        <AttendanceProofDialog mine={mine} action={action} onCancel={() => setProving(null)} onSubmit={(proof) => punch(proving, { proof, inDialog: true })} />
      ) : null}
      {asking ? (
        <ForgotDialog
          mine={mine}
          initialKind={action === "in" ? "In" : "Out"}
          initialTime={clock(now, timeZone)}
          title="طلب تسجيل بموافقة المسؤول"
          onCancel={() => setAsking(false)}
          onSubmit={async (input) => {
            const next = await client.request(input);
            apply(next);
            setAsking(false);
            setNotice({ kind: "ok", text: next.current && startPending(next.current) ? "أُرسل طلبك، وأنت الآن على رأس العمل." : "أُرسل طلبك إلى المسؤول." });
          }}
        />
      ) : null}
    </article>
  );
}

/** إذن الإشعارات على جوال الموظف، بضغطة مرة واحدة. لا يظهر لمن لا يصله التنبيه أصلاً. */
function PhoneAlerts({ mine, client, owner }: { mine: MyAttendance; client: AttendanceClient; owner: string }) {
  const [state, setState] = useState(phoneAlertState);
  const [failed, setFailed] = useState(false);
  const wanted = isOn(mine.settings, "saleNotice") && isOn(mine.settings, "mustPunch");
  useEffect(() => {
    if (wanted && state === "on") linkPhone(client, owner).then(() => setFailed(false), () => setFailed(true));
  }, [wanted, state, client, owner]);
  if (!wanted || state === "off" || (state === "on" && !failed)) return null;
  if (state === "install") return <p className="attendance-phone-alerts">لتصلك تنبيهات الدوام على iPhone: من زر المشاركة اختر «إضافة إلى الشاشة الرئيسية»، وافتح البرنامج منها.</p>;
  if (state === "blocked") return <p className="attendance-phone-alerts">تنبيهات الدوام ممنوعة على هذا الجوال. اسمح بالإشعارات للبرنامج من إعدادات الجوال.</p>;
  if (state === "on") return <p className="attendance-phone-alerts">تعذر تفعيل التنبيه على هذا الجوال الآن. سيُعاد عند فتح البرنامج مرة أخرى.</p>;
  return (
    <button type="button" className="attendance-phone-alerts" onClick={() => void Notification.requestPermission().then(() => setState(phoneAlertState()))}>
      <BellRing aria-hidden="true" />فعّل تنبيه الحضور على جوالك
    </button>
  );
}

/** تذكير داخل البطاقة حسب الجدول، بلا إشعارات خارج التطبيق. */
function Reminder({ mine, now }: { mine: MyAttendance; now: number }) {
  if (!mine.shift) return null;
  const [start, end] = [Date.parse(mine.shift.startAt), Date.parse(mine.shift.endAt)];
  if (isOn(mine.settings, "remindIn") && mine.state === "none" && now >= start && now < end) {
    return <p className="attendance-notice is-waiting" role="status">بدأ دوامك الساعة {clock12(mine.shift.startAt, mine.timeZone)}. لا تنسَ تسجيل حضورك.</p>;
  }
  if (isOn(mine.settings, "remindOut") && mine.state === "working" && now >= end) {
    return <p className="attendance-notice is-waiting" role="status">انتهى دوامك الساعة {clock12(mine.shift.endAt, mine.timeZone)}. لا تنسَ تسجيل انصرافك.</p>;
  }
  return null;
}

/** «ملخص شهري للموظف»: أول أيام الشهر، ويُغلق مرة واحدة. */
function MonthSummary({ mine, owner }: { mine: MyAttendance; owner: string }) {
  const key = `xtrapos.attendance.month.${owner}`;
  const [closed, setClosed] = useState(() => { try { return localStorage.getItem(key); } catch { return null; } });
  if (!mine.lastMonth || closed === mine.lastMonth.month) return null;
  const { month, summary } = mine.lastMonth;
  return (
    <p className="attendance-notice attendance-month-note">
      <span>{monthTitle(month)}: أيام العمل {daysText(summary.workDays)}، والساعات {hoursText(summary.completedMinutes)}{summary.incomplete ? `، وغير المكتمل ${summary.incomplete}` : ""}.</span>
      <button type="button" aria-label="إخفاء الملخص" onClick={() => { setClosed(month); try { localStorage.setItem(key, month); } catch { /* يظهر مرة أخرى فقط */ } }}><X aria-hidden="true" /></button>
    </p>
  );
}

function WorkingFacts({ period, timeZone, now }: { period: AttendancePeriod; timeZone: string; now: number | null }) {
  const minutes = now === null ? 0 : Math.max(0, Math.floor((now - Date.parse(period.inAt)) / 60000));
  return (
    <dl className="attendance-facts">
      <div><dt>وقت الحضور</dt><dd>{clock12(period.inAt, timeZone)}{startPending(period) ? <small>بانتظار الموافقة</small> : null}</dd></div>
      {period.breakSince ? <div><dt>بداية الاستراحة</dt><dd>{clock12(period.breakSince, timeZone)}</dd></div> : null}
      {now !== null ? <div><dt>مدة الدوام حتى الآن</dt><dd>{duration(minutes)}</dd></div> : null}
    </dl>
  );
}
