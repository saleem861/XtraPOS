import { ArrowLeft, ArrowRight, Check, CircleAlert, CircleCheck, ClipboardList, Clock, Plus, Undo2, Users, X } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { createDailyTasksClient, DailyTaskError, type DailyTask, type DailyTasksClient, type FieldValue, type FieldValues, type MyTasks, type TaskAct, type TaskField } from "../api/dailyTasks";
import { addDays, clock12, weekday } from "../attendance/attendanceRules";
import { answerText, cleanNumber, countTasks, dueText, isOpen, missingAnswer, needsReason, proofText, sortTasks } from "../dailyTasks/taskRules";
import { shortDate } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { Dialog } from "./AttendanceDialogs";
import { DateInput } from "./DateInput";
import { ScreenHeader } from "./ScreenHeader";
import { SuccessToast, type SuccessNotice } from "./SuccessToast";
import { Waiting } from "./Waiting";
import "./attendance.css";
import "./dailyTasks.css";

const REFRESH_MS = 5 * 60_000;
const messageOf = (failure: unknown) => (failure instanceof Error && failure.message ? failure.message : "تعذر تنفيذ الطلب.");

export interface MyTasksState { client: DailyTasksClient; mine: MyTasks | null; load: () => Promise<void> }

/** مهام اليوم لبطاقة الواجهة. الوحدة مطفأة أو خادم قديم بلا المهام: لا بطاقة ولا رسالة. */
export function useMyTasks(session: DeviceSession): MyTasksState {
  const client = useMemo(() => createDailyTasksClient(session), [session]);
  const [mine, setMine] = useState<MyTasks | null>(null);
  const load = useCallback(async () => {
    try {
      const next = await client.mine(undefined, true);
      setMine(next?.enabled && Array.isArray(next.tasks) ? next : null);
    } catch {
      // البطاقة تبقى على آخر ما عُرف، والخطأ يظهر داخل الشاشة نفسها.
    }
  }, [client]);
  useEffect(() => {
    void load();
    const back = () => { if (document.visibilityState === "visible") void load(); };
    const timer = window.setInterval(back, REFRESH_MS);
    document.addEventListener("visibilitychange", back);
    return () => {
      window.clearInterval(timer);
      document.removeEventListener("visibilitychange", back);
    };
  }, [load]);
  return { client, mine, load };
}

/** بطاقة «مهامي اليومية» في الواجهة: ما أُنجز، وما ينتظر، وأقرب مهمة. */
export function DailyTasksCard({ mine, onOpen }: { mine: MyTasks; onOpen: () => void }) {
  if (!mine.tasks.length) return null;
  const counts = countTasks(mine.tasks);
  const next = sortTasks(mine.tasks).find(isOpen);
  return (
    <button type="button" className={`daily-card${counts.late ? " is-late" : counts.left ? "" : " is-done"}`} data-screen="home.tasks" onClick={onOpen}>
      <span className="daily-card-icon" aria-hidden="true">{counts.left ? <ClipboardList /> : <CircleCheck />}</span>
      <span className="daily-card-body">
        <strong>{mine.title}</strong>
        <span>{counts.left ? `أُنجز ${counts.done} من ${counts.total}` : counts.unable ? `أُنجز ${counts.done} وتعذر ${counts.unable}` : "أُنجزت كل المهام"}{counts.late ? <b> · متأخر {counts.late}</b> : null}</span>
        {next ? <small>{next.late ? "المتأخرة" : "التالية"}: {next.title}</small> : null}
        <progress max={counts.total} value={counts.done} aria-label="نسبة المنجز" />
      </span>
    </button>
  );
}

/** «مهامي اليومية»: مهام الوردية الحالية، والأيام السابقة والقادمة من السهمين. */
export function MyTasksScreen({ client, initial, onBack }: { client: DailyTasksClient; initial: MyTasks | null; onBack: () => void }) {
  const [data, setData] = useState<MyTasks | null>(initial);
  const [error, setError] = useState("");
  const [toast, setToast] = useState<SuccessNotice | null>(null);
  const [openId, setOpenId] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const wanted = useRef<string | undefined>(undefined);
  // المعرّف يبقى حتى يصل رد: إعادة الضغط بعد انقطاع لا تُسجَّل مرتين.
  const pending = useRef<{ for: string; key: string } | null>(null);
  const running = useRef(false);

  const load = useCallback(async (day?: string) => {
    wanted.current = day;
    setError("");
    try {
      const next = await client.mine(day);
      if (wanted.current === day) setData(next);
    } catch (failure) {
      if (wanted.current === day) setError(messageOf(failure));
    }
  }, [client]);
  useEffect(() => { void load(); }, [load]);

  /** true: حُفظت. الخطأ يظهر حيث ضغط الموظف. */
  async function act(task: DailyTask, input: Omit<TaskAct, "key" | "version">): Promise<string> {
    if (running.current || !task.id) return "";
    running.current = true;
    setBusy(task.id);
    setError("");
    const same = JSON.stringify([task.id, task.version, input]);
    if (pending.current?.for !== same) pending.current = { for: same, key: crypto.randomUUID() };
    try {
      setData(await client.act(task.id, { ...input, key: pending.current.key, version: task.version }));
      pending.current = null;
      if (input.action !== "draft") {
        setToast({ id: Date.now(), title: input.action === "done" ? "تم التنفيذ" : input.action === "undo" ? "أُلغي التسجيل" : "سُجّل التعذر", detail: task.title });
      }
      return "";
    } catch (failure) {
      if (failure instanceof DailyTaskError && failure.status === 409) {
        const day = data?.day;
        pending.current = null;
        await client.mine(day).then(setData, () => undefined);
      }
      return failure instanceof DailyTaskError && failure.status === 0 ? `${failure.message} لم يُسجَّل شيء بعد، اضغط مرة أخرى.` : messageOf(failure);
    } finally {
      running.current = false;
      setBusy(null);
    }
  }

  const tasks = data ? sortTasks(data.tasks) : [];
  const counts = countTasks(tasks);
  const opened = tasks.find((task) => task.id && task.id === openId) ?? null;
  const today = !data || data.day === data.today;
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
            <div className={counts.unable ? "is-unable" : undefined}><dt>تعذر</dt><dd>{counts.unable}</dd></div>
          </dl>
        </>
      ) : null}
      {error ? <p className="form-error" role="alert">{error} <button type="button" className="cash-errors-link" onClick={() => void load(wanted.current)}>إعادة المحاولة</button></p> : null}
      {!data && !error ? <Waiting label="جاري تحميل المهام…" /> : null}
      {data && !tasks.length ? <p className="daily-empty">{today ? "لا توجد مهام عليك اليوم." : "لا توجد مهام في هذا اليوم."}</p> : null}
      <ul className="daily-list">
        {tasks.map((task, index) => (
          <TaskRow key={task.id ?? index} task={task} day={data!.day} timeZone={data!.timeZone} now={data!.now} busy={busy !== null}
            onOpen={() => setOpenId(task.id)}
            onAct={async (action) => setError(await act(task, { action }))} />
        ))}
      </ul>
      {opened ? (
        <TaskDialog key={opened.id} task={opened} day={data!.day} timeZone={data!.timeZone} now={data!.now} busy={busy !== null} onClose={() => setOpenId(null)} onAct={(input) => act(opened, input)} />
      ) : null}
      <SuccessToast notice={toast} onClose={() => setToast(null)} />
    </section>
  );
}

const opensLater = (task: DailyTask, now: string) => !!task.opensAt && Date.parse(task.opensAt) > Date.parse(now);

export function TaskState({ task }: { task: DailyTask }) {
  if (task.status === "Done") return <span className="daily-state is-done">{task.late ? "منجزة متأخرة" : "منجزة"}</span>;
  if (task.status === "Unable") return <span className="daily-state is-unable">تعذر التنفيذ</span>;
  if (task.id && task.locked) return <span className="daily-state is-late">لم تُنفذ</span>;
  if (task.late) return <span className="daily-state is-late">متأخرة</span>;
  if (task.status === "Draft") return <span className="daily-state is-draft">قيد التنفيذ</span>;
  return null;
}

function TaskRow({ task, day, timeZone, now, busy, onOpen, onAct }: {
  task: DailyTask; day: string; timeZone: string; now: string; busy: boolean; onOpen: () => void; onAct: (action: "done" | "undo") => void;
}) {
  const waiting = opensLater(task, now);
  const can = !!task.id && isOpen(task) && !task.locked && !waiting;
  return (
    <li className={`daily-task is-${task.status.toLowerCase()}${task.late && isOpen(task) ? " is-late" : ""}`}>
      <button type="button" className="daily-task-main" disabled={!task.id} onClick={onOpen}>
        <strong>{task.priority === 1 ? <CircleAlert aria-label="أهمية عالية" /> : null}{task.title}</strong>
        <span className="daily-task-facts">
          <span><Clock aria-hidden="true" />{dueText(task, day, timeZone)}</span>
          {isOpen(task) ? <span>{proofText(task.fields)}</span> : null}
          {task.shared ? <span><Users aria-hidden="true" />جماعية</span> : null}
          {task.section ? <span>{task.section}</span> : null}
          <TaskState task={task} />
        </span>
        {!isOpen(task) && task.finishedAt ? <small>{task.doneBy} · {clock12(task.finishedAt, timeZone)}{task.reason ? ` · ${task.reason}` : ""}</small> : null}
        {waiting && isOpen(task) ? <small>تُفتح {clock12(task.opensAt!, timeZone)}</small> : null}
      </button>
      {can ? (
        task.fields.length
          ? <button type="button" className="daily-action is-open" disabled={busy} onClick={onOpen}>{task.status === "Draft" ? "متابعة" : "تنفيذ"}</button>
          : <button type="button" className="daily-action" disabled={busy} aria-label={`تم التنفيذ: ${task.title}`} onClick={() => onAct("done")}><Check aria-hidden="true" />تم</button>
      ) : task.canUndo ? <button type="button" className="daily-action is-undo" disabled={busy} aria-label={`تراجع: ${task.title}`} onClick={() => onAct("undo")}><Undo2 aria-hidden="true" />تراجع</button> : null}
    </li>
  );
}

function TaskDialog({ task, day, timeZone, now, busy, onClose, onAct }: {
  task: DailyTask; day: string; timeZone: string; now: string; busy: boolean; onClose: () => void; onAct: (input: Omit<TaskAct, "key" | "version">) => Promise<string>;
}) {
  const [values, setValues] = useState<FieldValues>(task.values);
  const [saved, setSaved] = useState(() => JSON.stringify(task.values));
  const [unable, setUnable] = useState(false);
  const [reason, setReason] = useState("");
  const [error, setError] = useState("");
  const [stuck, setStuck] = useState(false);
  const can = (isOpen(task) || task.status === "Unable") && !task.locked && !opensLater(task, now);
  const dirty = JSON.stringify(values) !== saved;

  async function run(input: Omit<TaskAct, "key" | "version">) {
    setError("");
    const problem = await onAct(input);
    setError(problem);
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
        {task.reason ? <p className="daily-details">سبب التعذر: {task.reason}</p> : null}
        {can && !unable ? task.fields.map((field) => (
          <FieldInput key={field.key} field={field} value={values[field.key]} disabled={busy} onChange={(value) => { setError(""); setValues((current) => ({ ...current, [field.key]: value })); }} />
        )) : null}
        {!can ? <TaskAnswers task={task} /> : null}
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
export function TaskAnswers({ task }: { task: DailyTask }) {
  const answered = task.fields.filter((field) => task.values[field.key]);
  if (!answered.length) return null;
  return (
    <dl className="daily-answers">
      {answered.map((field) => <div key={field.key}><dt>{field.label}</dt><dd>{answerText(field, task.values[field.key])}</dd></div>)}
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
export function FieldInput({ field, value, disabled, onChange }: { field: TaskField; value: FieldValue | undefined; disabled?: boolean; onChange: (value: FieldValue) => void }) {
  const set = (patch: Partial<FieldValue>) => onChange({ ...value, ...patch });
  const list = value?.list ?? [];
  const options = field.options ?? [];
  const toggle = (option: string) => set({ list: list.includes(option) ? list.filter((entry) => entry !== option) : [...list, option] });
  const label = <span>{field.label}{field.required ? <i aria-label="إلزامي"> *</i> : null}{field.min != null || field.max != null ? <small> ({field.min != null ? `من ${field.min}` : ""}{field.min != null && field.max != null ? " " : ""}{field.max != null ? `حتى ${field.max}` : ""})</small> : null}</span>;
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
