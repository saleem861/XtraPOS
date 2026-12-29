import { ArrowLeft, ArrowRight, Check, CircleAlert, CircleCheck, ClipboardCheck, ClipboardList, Clock, CloudUpload, PartyPopper, Plus, Users, X } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState, useSyncExternalStore } from "react";
import { createDailyTasksClient, DailyTaskError, type DailyTask, type DailyTasksClient, type FieldValue, type FieldValues, type MyTasks, type TaskAct, type TaskField } from "../api/dailyTasks";
import { addDays, clock12, weekday } from "../attendance/attendanceRules";
import { answerText, cleanNumber, countTasks, dueText, isFile, isOpen, missingAnswer, needsReason, proofText, shownFields } from "../dailyTasks/taskRules";
import { createTaskOutbox, keepTyping, recallMine, rememberMine, typedValues, type QueuedAct, type TaskOutbox } from "../dailyTasks/taskOutbox";
import { shortDate } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { Dialog } from "./AttendanceDialogs";
import { DateInput } from "./DateInput";
import { ScreenHeader } from "./ScreenHeader";
import { SuccessToast, type SuccessNotice } from "./SuccessToast";
import { TaskFileThumb, TaskMediaField, type MediaPort } from "./TaskMedia";
import { Waiting } from "./Waiting";
import "./attendance.css";
import "./dailyTasks.css";

const REFRESH_MS = 5 * 60_000;
const RESEND_MS = 20_000;
const offline = (failure: unknown) => failure instanceof DailyTaskError && failure.status === 0;
const messageOf = (failure: unknown) => (failure instanceof Error && failure.message ? failure.message : "تعذر تنفيذ الطلب.");

export interface MyTasksState { client: DailyTasksClient; outbox: TaskOutbox; owner: string; mine: MyTasks | null;
  /** السجل شغّال في المحل، ولو كان صاحب الحساب مستثنى من مهامه. */
  running: boolean; load: () => Promise<void> }

/** مهام اليوم لبطاقة الواجهة. الوحدة مطفأة أو خادم قديم بلا المهام: لا بطاقة ولا رسالة. */
export function useMyTasks(session: DeviceSession, owner: string): MyTasksState {
  const client = useMemo(() => createDailyTasksClient(session), [session]);
  const outbox = useMemo(() => createTaskOutbox(client, owner), [client, owner]);
  const [mine, setMine] = useState<MyTasks | null>(null);
  const [running, setRunning] = useState(false);
  const load = useCallback(async () => {
    try {
      await outbox.flush();
      const next = await client.mine(undefined, true);
      const shown = next?.enabled && Array.isArray(next.tasks) ? next : null;
      setMine(shown);
      setRunning(!!shown || next?.running === true);
      if (shown) rememberMine(owner, shown);
    } catch (failure) {
      // بلا اتصال: آخر ما وصل. وغيره تبقى البطاقة على ما عُرف، والخطأ يظهر داخل الشاشة نفسها.
      if (offline(failure)) setMine((current) => recallMine(owner) ?? current);
    }
  }, [client, outbox, owner]);
  useEffect(() => {
    void load();
    const back = () => { if (document.visibilityState === "visible") void load(); };
    const timer = window.setInterval(back, REFRESH_MS);
    document.addEventListener("visibilitychange", back);
    window.addEventListener("online", back);
    // ما لم يصل يُعاد إرساله وحده حتى يصل.
    const resend = window.setInterval(() => {
      const { files, acts } = outbox.state();
      if (files.length || acts.some((act) => !act.error)) void outbox.flush().then((next) => { if (next) setMine(next); });
    }, RESEND_MS);
    return () => {
      window.clearInterval(timer);
      window.clearInterval(resend);
      window.removeEventListener("online", back);
      document.removeEventListener("visibilitychange", back);
    };
  }, [load, outbox]);
  return { client, outbox, owner, mine, running: running || !!mine, load };
}

/** بطاقة «مهامي اليومية» في الواجهة: ما أُنجز، وما ينتظر، وأقرب مهمة. */
export function DailyTasksCard({ mine, onOpen }: { mine: MyTasks; onOpen: () => void }) {
  if (!mine.tasks.length) return null;
  const counts = countTasks(mine.tasks);
  const next = mine.tasks.find(isOpen);
  return (
    <button type="button" className={`daily-card${counts.late ? " is-late" : counts.left ? "" : " is-done"}`} data-screen="home.tasks" onClick={onOpen}>
      <span className="daily-card-icon" aria-hidden="true">{counts.left ? <ClipboardList /> : <CircleCheck />}</span>
      <span className="daily-card-body">
        <strong>{mine.title}</strong>
        <span>{counts.left ? `أُنجز ${counts.done} من ${counts.total}` : counts.unable ? `أُنجز ${counts.done} وتعذر ${counts.unable}` : "أُنجزت كل المهام"}{counts.returned ? <b> · للتصحيح {counts.returned}</b> : counts.late ? <b> · متأخر {counts.late}</b> : null}</span>
        {next ? <small>{next.review === "Returned" ? "أُعيدت للتصحيح" : next.late ? "المتأخرة" : "التالية"}: {next.title}</small> : null}
        <progress max={counts.total} value={counts.done} aria-label="نسبة المنجز" />
      </span>
    </button>
  );
}

/** «مهامي اليومية»: مهام الوردية الحالية، والأيام السابقة والقادمة من السهمين. */
export function MyTasksScreen({ client, outbox, owner, initial, onBack, onInventory }: { client: DailyTasksClient; outbox: TaskOutbox; owner: string; initial: MyTasks | null; onBack: () => void; onInventory?: () => void }) {
  const [data, setData] = useState<MyTasks | null>(initial);
  const [error, setError] = useState("");
  const [cut, setCut] = useState(false);
  const box = useSyncExternalStore(outbox.subscribe, outbox.state);
  const [toast, setToast] = useState<SuccessNotice | null>(null);
  const [openId, setOpenId] = useState<string | null>(null);
  const [fresh, setFresh] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const wanted = useRef<string | undefined>(undefined);
  // المعرّف يبقى حتى يصل رد: إعادة الضغط بعد انقطاع لا تُسجَّل مرتين.
  const pending = useRef<{ for: string; key: string } | null>(null);
  const running = useRef(false);
  const shiftKey = useRef<string | null>(null);

  const show = useCallback((next: MyTasks) => {
    setData(next);
    setCut(false);
    if (next.day === next.today) rememberMine(owner, next);
  }, [owner]);
  // وصل ما كان محفوظاً، أو تحدّثت البطاقة: الشاشة تتبعها ما دامت على اليوم.
  useEffect(() => { if (initial && wanted.current === undefined && !running.current) setData(initial); }, [initial]);

  const load = useCallback(async (day?: string) => {
    wanted.current = day;
    setError("");
    try {
      if (day === undefined) await outbox.flush();
      const next = await client.mine(day);
      if (wanted.current === day) show(next);
    } catch (failure) {
      if (wanted.current !== day) return;
      if (offline(failure) && day === undefined) setCut(true);
      else setError(messageOf(failure));
    }
  }, [client, outbox, show]);

  // ما دام الاتصال مقطوعاً تُعاد المحاولة وحدها.
  useEffect(() => {
    if (!cut) return;
    const again = () => { if (!running.current) void load(wanted.current); };
    const timer = window.setInterval(again, RESEND_MS);
    window.addEventListener("online", again);
    return () => { window.clearInterval(timer); window.removeEventListener("online", again); };
  }, [cut, load]);
  useEffect(() => { void load(); }, [load]);

  /** علامة الصح تنط مرة واحدة عند الإنجاز، مع اهتزاز خفيف حيث يتوفر. */
  const celebrate = (id: string) => {
    setFresh(id);
    try { navigator.vibrate?.(30); } catch { /* لا اهتزاز على هذا الجهاز */ }
  };

  /** true: حُفظت. الخطأ يظهر حيث ضغط الموظف. */
  async function act(task: DailyTask, input: Omit<TaskAct, "key" | "version">): Promise<string> {
    if (running.current || !task.id) return "";
    running.current = true;
    setBusy(task.id);
    setError("");
    const same = JSON.stringify([task.id, task.version, input]);
    if (pending.current?.for !== same) pending.current = { for: same, key: crypto.randomUUID() };
    try {
      await outbox.loaded;
      await outbox.uploadFor(task.id);
      show(await client.act(task.id, { ...input, key: pending.current.key, version: task.version }));
      pending.current = null;
      await outbox.forget(task.id);
      // الإنجاز والتراجع يظهران على الزر نفسه، بلا رسالة.
      if (input.action === "done") celebrate(task.id);
      else if (input.action === "undo") setFresh(null);
      else if (input.action !== "draft") setToast({ id: Date.now(), title: "سُجّل التعذر", detail: task.title });
      return "";
    } catch (failure) {
      if (failure instanceof DailyTaskError && failure.status === 409) {
        const day = data?.day;
        pending.current = null;
        await client.mine(day).then(show, () => undefined);
      }
      if (offline(failure) && input.action !== "undo") {
        // يبقى على الجهاز بمعرّفه نفسه، فإن كان قد وصل فعلاً لا يُسجَّل مرتين.
        try {
          await outbox.queue({ item: task.id, title: task.title, action: input.action, values: input.values ?? {}, reason: input.reason, version: task.version, key: pending.current!.key, time: Date.now() });
        } catch { return "لا اتصال، وتعذر الحفظ على هذا الجهاز. أعد المحاولة."; }
        pending.current = null;
        setCut(true);
        if (input.action === "done") celebrate(task.id);
        else if (input.action !== "draft") setToast({ id: Date.now(), title: "حُفظت على الجهاز", detail: "تُرسل وحدها عند عودة الاتصال" });
        return "";
      }
      return messageOf(failure);
    } finally {
      running.current = false;
      setBusy(null);
    }
  }

  // بالترتيب الذي ضبطه المدير في النموذج، كما يرسله الخادم.
  const tasks = data ? data.tasks : [];
  const counts = countTasks(tasks);
  // الشريط يعد ما وصل فعلاً، مثل الأرقام فوقه.
  const finished = counts.done;
  async function answer(day: string) {
    if (running.current) return;
    running.current = true;
    setBusy("shift");
    setError("");
    try {
      show(await client.answerShift({ key: (shiftKey.current ??= crypto.randomUUID()), day }));
      shiftKey.current = null;
      setToast({ id: Date.now(), title: "وصل ردك للمسؤول" });
    } catch (failure) {
      if (!offline(failure)) shiftKey.current = null;
      setError(messageOf(failure));
    } finally {
      running.current = false;
      setBusy(null);
    }
  }

  const opened = tasks.find((task) => task.id && task.id === openId) ?? null;
  const today = !data || data.day === data.today;
  const waiting = box.acts.filter((act) => !act.error).length;
  // رُفضت بعد عودة الاتصال ولم تعد في القائمة (أُعفي منها أو نُقلت): السبب لا يضيع.
  const lost = data ? box.acts.filter((act) => act.error && today && !tasks.some((task) => task.id === act.item)) : [];
  return (
    <section className="card settings-screen daily-screen" dir="rtl">
      <ScreenHeader title={data?.title ?? "مهامي اليومية"} onBack={onBack} />
      {data ? (
        <>
          <nav className="daily-days" aria-label="اليوم">
            <button type="button" aria-label="اليوم السابق" onClick={() => void load(addDays(data.day, -1))}><ArrowRight aria-hidden="true" /></button>
            <strong>{today ? "اليوم" : weekday(data.day)} <small>{shortDate(data.day)}</small></strong>
            <button type="button" aria-label="اليوم التالي" onClick={() => void load(addDays(data.day, 1))}><ArrowLeft aria-hidden="true" /></button>
            {today ? null : <button type="button" className="daily-today" onClick={() => void load()}>عودة لليوم</button>}
          </nav>
          <dl className="daily-counts">
            <div className="is-done"><dt>المنجز</dt><dd>{counts.done}</dd></div>
            <div><dt>المتبقي</dt><dd>{counts.left}</dd></div>
            <div className={counts.late ? "is-late" : undefined}><dt>المتأخر</dt><dd>{counts.late}</dd></div>
            <div className={counts.returned ? "is-unable" : undefined}><dt>للتصحيح</dt><dd>{counts.returned}</dd></div>
          </dl>
          {counts.total ? (
            <div className="daily-progress">
              <span role="progressbar" aria-label="المنجز من المهام" aria-valuemin={0} aria-valuemax={counts.total} aria-valuenow={finished}><i style={{ width: `${Math.round((finished / counts.total) * 100)}%` }} /></span>
              <small>{finished} من {counts.total}</small>
            </div>
          ) : null}
          {today && counts.total > 0 && finished === counts.total ? <p className="daily-alldone"><PartyPopper aria-hidden="true" />خلصت كل مهام اليوم</p> : null}
        </>
      ) : null}
      {error ? <p className="form-error" role="alert">{error} <button type="button" className="cash-errors-link" onClick={() => void load(wanted.current)}>إعادة المحاولة</button></p> : null}
      {cut || waiting ? (
        <p className="attendance-notice is-waiting daily-offline" role="status"><CloudUpload aria-hidden="true" /><span>{waiting ? `بانتظار المزامنة: ${waiting}. ${cut ? "تُرسل وحدها عند عودة الاتصال." : "جاري الإرسال."}` : "لا اتصال الآن. تعمل بشكل طبيعي، وما تنجزه يُرسل عند عودة الاتصال."}</span>
          <button type="button" className="ghost-button" onClick={() => void load()}>إرسال الآن</button></p>
      ) : null}
      {data?.shift && today ? (
        <p className="attendance-notice is-waiting daily-offline" role="status"><span>{data.shift.by} طلب تصحيح وردية {shortDate(data.shift.day)}: {data.shift.note}</span>
          <button type="button" className="ghost-button" disabled={busy !== null} onClick={() => void answer(data.shift!.day)}>أنهيت التصحيح</button></p>
      ) : null}
      {lost.map((act) => <p key={act.item} className="form-error" role="alert">«{act.title}»: {act.error} <button type="button" className="cash-errors-link" onClick={() => void outbox.forget(act.item)}>حسناً</button></p>)}
      {!data && !error ? cut ? <p className="daily-empty">لم تصل مهام اليوم إلى هذا الجهاز بعد. اتصل بالإنترنت ثم أعد المحاولة.</p> : <Waiting label="جاري تحميل المهام…" /> : null}
      {data && !tasks.length ? <p className="daily-empty">{today ? "لا توجد مهام عليك اليوم." : "لا توجد مهام في هذا اليوم."}</p> : null}
      <ul className="daily-list">
        {tasks.map((task, index) => (
          <TaskRow key={task.id ?? index} task={task} day={data!.day} timeZone={data!.timeZone} now={data!.now} busy={busy !== null} queued={box.acts.find((act) => act.item === task.id)} fresh={!!task.id && fresh === task.id}
            onForget={() => { if (task.id) void outbox.forget(task.id); }}
            onOpen={() => setOpenId(task.id)}
            onAct={async (action) => setError(await act(task, { action }))} />
        ))}
      </ul>
      {opened ? (
        <TaskDialog key={opened.id} task={opened} day={data!.day} timeZone={data!.timeZone} now={data!.now} busy={busy !== null} queued={box.acts.find((act) => act.item === opened.id)} onInventory={onInventory}
          media={{
            files: opened.files ?? [], pending: box.files.filter((file) => file.item === opened.id), load: (id, thumb) => client.file(id, thumb),
            add: async (field, captured) => {
              const key = crypto.randomUUID();
              await outbox.addFile({ key, item: opened.id!, field: field.key, ...captured, takenAt: new Date().toISOString() });
              return key;
            },
          }}
          onClose={() => setOpenId(null)} onAct={(input) => act(opened, input)} />
      ) : null}
      <SuccessToast notice={toast} onClose={() => setToast(null)} />
    </section>
  );
}

const opensLater = (task: DailyTask, now: string) => !!task.opensAt && Date.parse(task.opensAt) > Date.parse(now);

export function TaskState({ task }: { task: DailyTask }) {
  if (task.status === "Exempt") return <span className="daily-state">معفاة</span>;
  if (task.review === "Rejected") return <span className="daily-state is-late">مرفوضة</span>;
  if (task.review === "Returned" && isOpen(task)) return <span className="daily-state is-unable">{task.locked ? "لم تُصحَّح" : "مطلوبة للتصحيح"}</span>;
  if (task.review === "Waiting") return <span className="daily-state is-draft">بانتظار الاعتماد{task.late ? " · متأخرة" : ""}</span>;
  if (task.review === "Approved") return <span className="daily-state is-done">معتمدة{task.late ? " · متأخرة" : ""}</span>;
  if (task.status === "Done") return <span className="daily-state is-done">{task.late ? "منجزة متأخرة" : "منجزة"}</span>;
  if (task.status === "Unable") return <span className="daily-state is-unable">تعذر التنفيذ</span>;
  if (task.id && task.locked) return <span className="daily-state is-late">لم تُنفذ</span>;
  if (task.late) return <span className="daily-state is-late">متأخرة</span>;
  if (task.status === "Draft") return <span className="daily-state is-draft">قيد التنفيذ</span>;
  return null;
}

function TaskRow({ task, day, timeZone, now, busy, queued, fresh, onForget, onOpen, onAct }: {
  task: DailyTask; day: string; timeZone: string; now: string; busy: boolean; queued?: QueuedAct; fresh: boolean; onForget: () => void; onOpen: () => void; onAct: (action: "done" | "undo") => void;
}) {
  const waiting = opensLater(task, now);
  const can = !!task.id && isOpen(task) && !task.locked && !waiting;
  // أُنجزت على الجهاز وتنتظر الإرسال: تظهر منجزة من لحظتها.
  const sent = can && !!queued && !queued.error && queued.action === "done";
  return (
    <li className={`daily-task is-${task.status.toLowerCase()}${task.late && isOpen(task) ? " is-late" : ""}${task.status === "Done" || sent ? " is-struck" : ""}`}>
      <button type="button" className="daily-task-main" disabled={!task.id} onClick={onOpen}>
        <strong>{task.priority === 1 ? <CircleAlert aria-label="أهمية عالية" /> : null}{task.title}</strong>
        <span className="daily-task-facts">
          <span><Clock aria-hidden="true" />{dueText(task, day, timeZone)}</span>
          {isOpen(task) ? <span>{proofText(task.fields)}</span> : null}
          {task.shared ? <span><Users aria-hidden="true" />جماعية</span> : null}
          {task.section ? <span>{task.section}</span> : null}
          {task.insteadOf ? <span>بدلاً من {task.insteadOf}</span> : null}
          {queued && !queued.error ? <span className="daily-state is-draft">بانتظار المزامنة</span> : <TaskState task={task} />}
        </span>
        {task.reviewNote ? <small className="daily-note">{task.reviewedBy}: {task.reviewNote}</small> : null}
        {queued?.error ? <small className="daily-refused">لم تُقبل: {queued.error}</small> : null}
        {!isOpen(task) && task.finishedAt ? <small>{task.doneBy} · {clock12(task.finishedAt, timeZone)}{task.reason ? ` · ${task.reason}` : ""}</small> : null}
        {waiting && isOpen(task) ? <small>تُفتح {clock12(task.opensAt!, timeZone)}</small> : null}
      </button>
      {can && queued && !queued.error ? (
        <>
          <button type="button" className="daily-undo" disabled={busy} aria-label={`إلغاء إرسال ${task.title}`} onClick={onForget}>تراجع</button>
          {sent ? <span className={`daily-check${fresh ? " is-fresh" : ""}`} aria-hidden="true"><Check /></span> : null}
        </>
      ) : can ? (
        // كل المهام زرها «تم». ما يحتاج إجابة أو صورة يفتح نافذته أولاً.
        <button type="button" className="daily-done" disabled={busy} aria-label={`تم التنفيذ: ${task.title}`} onClick={task.fields.length ? onOpen : () => onAct("done")}>تم</button>
      ) : (
        <>
          {task.canUndo ? <button type="button" className="daily-undo" disabled={busy} aria-label={`تراجع: ${task.title}`} onClick={() => onAct("undo")}>تراجع</button> : null}
          {task.status === "Done" ? <span className={`daily-check${fresh ? " is-fresh" : ""}`} role="img" aria-label="منجزة"><Check aria-hidden="true" /></span> : null}
        </>
      )}
    </li>
  );
}

function TaskDialog({ task, day, timeZone, now, busy, queued, media, onClose, onAct, onInventory }: {
  task: DailyTask; day: string; timeZone: string; now: string; busy: boolean; queued?: QueuedAct; media: MediaPort; onClose: () => void; onInventory?: () => void; onAct: (input: Omit<TaskAct, "key" | "version">) => Promise<string>;
}) {
  const [values, setValues] = useState<FieldValues>(() => queued?.values ?? typedValues(task.id!, task.version) ?? task.values);
  const [saved, setSaved] = useState(() => JSON.stringify(task.values));
  const [unable, setUnable] = useState(false);
  const [reason, setReason] = useState("");
  const [error, setError] = useState("");
  const [stuck, setStuck] = useState(false);
  const can = (isOpen(task) || task.status === "Unable") && !task.locked && !opensLater(task, now);
  const dirty = JSON.stringify(values) !== saved;

  const change = (key: string, value: FieldValue) => {
    setError("");
    setValues((current) => {
      const next = { ...current, [key]: value };
      keepTyping(task.id!, task.version, next);
      return next;
    });
  };

  async function run(input: Omit<TaskAct, "key" | "version">) {
    setError("");
    const problem = await onAct(input);
    setError(problem);
    if (!problem) keepTyping(task.id!, task.version, null);
    return !problem;
  }

  async function finish() {
    const missing = missingAnswer(task.fields, values);
    if (missing) { setError(missing); return; }
    if (await run({ action: "done", values })) onClose();
  }

  /** الإغلاق لا يضيّع ما عُبّئ: يُحفظ مسودة أولاً. */
  async function close() {
    if (busy) return;
    if (!can || !dirty || task.status === "Unable" || stuck) { onClose(); return; }
    if (await run({ action: "draft", values })) onClose();
    else setStuck(true);
  }

  return (
    <Dialog title={task.title} onCancel={() => void close()}>
      <div className="daily-dialog">
        <p className="daily-task-facts"><span><Clock aria-hidden="true" />{dueText(task, day, timeZone)}</span><TaskState task={task} /></p>
        {task.details ? <p className="daily-details">{task.details}</p> : null}
        {/* المهمة تُنفَّذ من «الجرد»: ما عُبّئ هنا يبقى محفوظاً على الجهاز حتى يعود. */}
        {task.link === "inventory" && onInventory && can ? <button type="button" className="ghost-button daily-link" disabled={busy} onClick={onInventory}><ClipboardCheck aria-hidden="true" />فتح الجرد</button> : null}
        {task.reason ? <p className="daily-details">سبب التعذر: {task.reason}</p> : null}
        {task.reviewNote ? <p className="attendance-notice is-waiting">{task.reviewedBy}: {task.reviewNote}</p> : null}
        {can && !unable ? shownFields(task.fields, values).map((field) => (
          <FieldInput key={field.key} field={field} value={values[field.key]} disabled={busy} media={media} onChange={(value) => change(field.key, value)} />
        )) : null}
        {!can ? <TaskAnswers task={task} load={media.load} /> : null}
        {unable ? (
          <label className="daily-field"><span>ما الذي منع التنفيذ؟</span>
            <textarea autoFocus maxLength={500} value={reason} onChange={(event) => setReason(event.target.value)} placeholder="سبب مختصر" /></label>
        ) : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="attendance-dialog-actions">
          {unable ? <>
            <button type="button" className="primary-button is-danger" disabled={busy || !reason.trim()} onClick={async () => { if (await run({ action: "unable", values, reason: reason.trim() })) onClose(); }}>تأكيد التعذر</button>
            <button type="button" className="ghost-button" disabled={busy} onClick={() => { setUnable(false); setError(""); }}>رجوع</button>
          </> : can ? <>
            <button type="button" className="primary-button" disabled={busy} onClick={() => void finish()}>{busy ? "جاري الحفظ…" : "تم التنفيذ"}</button>
            {task.status !== "Unable" ? <button type="button" className="ghost-button is-danger" disabled={busy} onClick={() => { setUnable(true); setError(""); }}>تعذر التنفيذ</button> : null}
            {task.fields.length && task.status !== "Unable" ? (
              <button type="button" className="ghost-button" disabled={busy || !dirty} onClick={async () => { if (await run({ action: "draft", values })) { setSaved(JSON.stringify(values)); onClose(); } }}>حفظ مسودة</button>
            ) : null}
          </> : null}
          {!unable ? <button type="button" className="ghost-button" disabled={busy} onClick={() => void close()}>{stuck ? "إغلاق دون حفظ" : "إغلاق"}</button> : null}
        </div>
      </div>
    </Dialog>
  );
}

/** ما عبّأه الموظف، للقراءة فقط. */
export function TaskAnswers({ task, load }: { task: DailyTask; load: MediaPort["load"] }) {
  const answered = task.fields.filter((field) => task.values[field.key]);
  if (!answered.length) return null;
  return (
    <dl className="daily-answers">
      {answered.map((field) => <div key={field.key}><dt>{field.label}</dt><dd>{isFile(field.kind) ? (
        <span className="daily-thumbs">{(task.files ?? []).filter((file) => task.values[field.key].list?.includes(file.id)).map((file, index) => <TaskFileThumb key={file.id} file={file} label={`${field.label} ${index + 1}`} load={load} />)}</span>
      ) : answerText(field, task.values[field.key])}</dd></div>)}
    </dl>
  );
}

function Pair({ label, value, options, disabled, onPick }: { label: string; value: string | null | undefined; options: [string, string][]; disabled?: boolean; onPick: (value: string) => void }) {
  return (
    <div className="daily-pair" role="group" aria-label={label}>
      {options.map(([key, text], index) => (
        <button key={key} type="button" disabled={disabled} aria-pressed={value === key} className={value === key ? (index ? "is-bad" : "is-ok") : undefined} onClick={() => onPick(key)}>{index ? <X aria-hidden="true" /> : <Check aria-hidden="true" />}{text}</button>
      ))}
    </div>
  );
}

/** حقل واحد من النموذج كما يراه الموظف (وتستعمله المعاينة). */
export function FieldInput({ field, value, disabled, media, onChange }: { field: TaskField; value: FieldValue | undefined; disabled?: boolean; media?: MediaPort; onChange: (value: FieldValue) => void }) {
  const set = (patch: Partial<FieldValue>) => onChange({ ...value, ...patch });
  const list = value?.list ?? [];
  const options = field.options ?? [];
  const toggle = (option: string) => set({ list: list.includes(option) ? list.filter((entry) => entry !== option) : [...list, option] });
  const label = <span>{field.label}{field.required ? <i aria-label="إلزامي"> *</i> : null}{!isFile(field.kind) && (field.min != null || field.max != null) ? <small> ({field.min != null ? `من ${field.min}` : ""}{field.min != null && field.max != null ? " " : ""}{field.max != null ? `حتى ${field.max}` : ""})</small> : null}</span>;
  let input;
  if (field.kind === "confirm" || field.kind === "match") {
    input = <Pair label={field.label} value={value?.text} disabled={disabled} options={field.kind === "confirm" ? [["yes", "نعم"], ["no", "لا"]] : [["ok", "مطابق"], ["bad", "غير مطابق"]]} onPick={(text) => set({ text })} />;
  } else if (field.kind === "inspect") {
    input = (
      <div className="daily-inspect">
        {options.map((option, index) => (
          <div key={option}><span>{option}</span>
            <Pair label={option} value={list[index]} disabled={disabled} options={[["ok", "سليم"], ["bad", "خلل"]]} onPick={(result) => set({ list: options.map((_, position) => (position === index ? result : list[position] ?? "")) })} />
          </div>
        ))}
      </div>
    );
  } else if (field.kind === "choice") {
    input = <div className="daily-options" role="group" aria-label={field.label}>{options.map((option) => <button key={option} type="button" disabled={disabled} aria-pressed={value?.text === option} onClick={() => set({ text: option })}>{option}</button>)}</div>;
  } else if (field.kind === "multi" || field.kind === "checklist") {
    input = (
      <div className="daily-checks" role="group" aria-label={field.label}>
        {options.map((option) => <label key={option}><input type="checkbox" disabled={disabled} checked={list.includes(option)} onChange={() => toggle(option)} /><span>{option}</span></label>)}
      </div>
    );
  } else if (isFile(field.kind)) {
    input = <TaskMediaField field={field} ids={list} media={media} disabled={disabled} onChange={(ids) => set({ list: ids })} />;
  } else if (field.kind === "list") {
    input = <LinesInput label={field.label} lines={list} disabled={disabled} onChange={(lines) => set({ list: lines })} />;
  } else if (field.kind === "long") {
    input = <textarea aria-label={field.label} disabled={disabled} maxLength={2000} value={value?.text ?? ""} onChange={(event) => set({ text: event.target.value })} />;
  } else if (field.kind === "date") {
    input = <DateInput aria-label={field.label} disabled={disabled} value={value?.text ?? ""} onChange={(event) => set({ text: event.target.value })} />;
  } else {
    const numeric = field.kind === "number" || field.kind === "percent";
    const unit = field.kind === "percent" ? "%" : field.unit;
    input = (
      <span className="daily-unit">
        <input aria-label={field.label} disabled={disabled} type={field.kind === "time" ? "time" : "text"} inputMode={numeric ? "decimal" : undefined} maxLength={numeric ? 15 : 300} value={value?.text ?? ""}
          onChange={(event) => set({ text: numeric ? cleanNumber(event.target.value) : event.target.value })} />
        {unit ? <b>{unit}</b> : null}
      </span>
    );
  }
  return (
    <div className="daily-field">
      {label}
      {input}
      {needsReason(field, value) ? <input aria-label={`سبب ${field.label}`} disabled={disabled} maxLength={500} value={value?.reason ?? ""} placeholder="اكتب السبب" onChange={(event) => set({ reason: event.target.value })} /> : null}
    </div>
  );
}

/** أسطر مفتوحة العدد: «إضافة» أو زر الإدخال ينقل للسطر التالي. */
export function LinesInput({ label, lines, disabled, placeholder, onChange }: { label: string; lines: string[]; disabled?: boolean; placeholder?: string; onChange: (lines: string[]) => void }) {
  const [text, setText] = useState("");
  function add() {
    const line = text.trim();
    if (!line) return;
    if (!lines.includes(line)) onChange([...lines, line]);
    setText("");
  }
  return (
    <div className="daily-lines">
      {lines.map((line, index) => (
        <div key={line}><span>{line}</span><button type="button" disabled={disabled} aria-label={`حذف ${line}`} onClick={() => onChange(lines.filter((_, position) => position !== index))}><X aria-hidden="true" /></button></div>
      ))}
      <div>
        {/* ما كُتب ولم يُضف يُضاف عند مغادرة الخانة، فلا يضيع آخر سطر. */}
        <input aria-label={`إضافة إلى ${label}`} disabled={disabled} maxLength={150} value={text} placeholder={placeholder ?? "اكتب ثم أضف"} enterKeyHint="next" onChange={(event) => setText(event.target.value)} onBlur={add}
          onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); add(); } }} />
        <button type="button" disabled={disabled || !text.trim()} onClick={add}><Plus aria-hidden="true" />إضافة</button>
      </div>
    </div>
  );
}
