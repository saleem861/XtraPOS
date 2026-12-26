import { ChevronDown, RefreshCw } from "lucide-react";
import { useCallback, useEffect, useMemo, useState } from "react";
import { createDailyTasksClient, type DailyTask, type DailyTasksClient, type FollowedDay, type TaskEvent } from "../api/dailyTasks";
import { clock12, stampIn } from "../attendance/attendanceRules";
import { completion, countTasks, dueText, isOpen, peopleOf, PRIORITY_TEXT, type PersonDay } from "../dailyTasks/taskRules";
import { shortDate } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { TaskAnswers, TaskState } from "./DailyTasks";
import { DateInput } from "./DateInput";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./attendance.css";
import "./dailyTasks.css";

type Show = "all" | "late" | "unable" | "issue" | "left" | "done";
const SHOW: Record<Show, (task: DailyTask) => boolean> = {
  all: () => true,
  done: (task) => task.status === "Done",
  left: isOpen,
  late: (task) => isOpen(task) && task.late,
  unable: (task) => task.status === "Unable",
  issue: (task) => task.issue,
};

/** «متابعة المهمات»: ما يحتاج تدخلاً أولاً. المدير لكل الفروع والمشرف لفروعه. */
export function DailyTasksFollowScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createDailyTasksClient(session), [session]);
  const [data, setData] = useState<FollowedDay | null>(null);
  const [day, setDay] = useState("");
  const [branch, setBranch] = useState("");
  const [person, setPerson] = useState("");
  const [priority, setPriority] = useState("");
  const [show, setShow] = useState<Show>("all");
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState("");

  const load = useCallback(async () => {
    setLoading(true);
    setError("");
    try {
      setData(await client.day(day || undefined));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر تحميل المهام.");
    } finally {
      setLoading(false);
    }
  }, [client, day]);
  useEffect(() => { void load(); }, [load]);

  const inBranch = (data?.tasks ?? []).filter((task) => !branch || task.branchId === branch);
  const names = [...new Map(inBranch.filter((task) => task.employeeId).map((task) => [task.employeeId!, task.employeeName!]))].sort((left, right) => left[1].localeCompare(right[1], "ar"));
  const scoped = inBranch.filter((task) => (!person || task.employeeId === person) && (!priority || String(task.priority) === priority));
  // الغائب يظهر في القائمة، ولا يدخل في الأرقام.
  const counted = scoped.filter((task) => !task.employeeId || !data!.absent.includes(task.employeeId));
  const counts = countTasks(counted);
  const rate = completion(counted);
  const rows = data ? peopleOf(data, scoped).filter((row) => row.tasks.some(SHOW[show]) && (show === "all" || !row.absent)) : [];
  const tile = (key: Show, label: string, value: number, tone?: string) => (
    <button type="button" className={`${tone && value ? tone : ""}${show === key ? " is-on" : ""}`} aria-pressed={show === key} onClick={() => setShow(show === key ? "all" : key)}><small>{label}</small><b>{value}</b></button>
  );

  return (
    <section className="card settings-screen daily-screen daily-follow" dir="rtl">
      <ScreenHeader title="متابعة المهمات" onBack={onBack} />
      <FloatingFilters
        className="daily-filters"
        active={!!person || !!priority}
        summary={[names.find(([id]) => id === person)?.[1], priority ? `أهمية ${PRIORITY_TEXT[Number(priority)]}` : ""].filter(Boolean).join(" · ") || "كل الموظفين"}
        resetKey={`${day}|${branch}|${person}|${priority}`}
        main={<>
          <label><span>التاريخ</span><DateInput aria-label="التاريخ" value={day || data?.day || ""} max={data?.today} onChange={(event) => { setDay(event.target.value); }} /></label>
          <label><span>الفرع</span>
            <select aria-label="الفرع" value={branch} onChange={(event) => { setBranch(event.target.value); setPerson(""); }}><option value="">كل الفروع</option>{data?.branches.map((entry) => <option key={entry.id} value={entry.id}>{entry.name}</option>)}</select></label>
        </>}
      >
        <label><span>الموظف</span>
          <select aria-label="الموظف" value={person} onChange={(event) => setPerson(event.target.value)}><option value="">كل الموظفين</option>{names.map(([id, name]) => <option key={id} value={id}>{name}</option>)}</select></label>
        <label><span>الأهمية</span>
          <select aria-label="الأهمية" value={priority} onChange={(event) => setPriority(event.target.value)}><option value="">كل المهام</option>{[1, 2, 3].map((value) => <option key={value} value={value}>{PRIORITY_TEXT[value]}</option>)}</select></label>
        <button type="button" className="ghost-button daily-refresh" disabled={loading} onClick={() => void load()}><RefreshCw aria-hidden="true" />تحديث</button>
      </FloatingFilters>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {!data && !error ? <Waiting label="جاري تحميل المهام…" /> : null}
      {data ? (
        <>
          {!data.enabled ? <p className="attendance-notice is-waiting">سجل المهمات متوقف. فعّله من «إعدادات المهمات والنماذج».</p> : null}
          <div className="daily-tiles" role="group" aria-label="ملخص اليوم">
            {tile("all", "المستحقة", counts.total)}
            {tile("done", "المنجزة", counts.done, "is-done")}
            {tile("left", "المتبقية", counts.left)}
            {tile("late", "المتأخرة", counts.late, "is-late")}
            {tile("unable", "تعذر تنفيذها", counts.unable, "is-unable")}
            {tile("issue", "فيها خلل", counts.issues, "is-unable")}
          </div>
          <p className="daily-rate">نسبة الإنجاز: <b>{rate === null ? "لا ينطبق" : `${rate}%`}</b>{rate === null ? "" : ` (${counts.done} من ${counts.total} حسب الأوزان)`}{data.absent.length ? " · من لم يسجل حضوره لا تُحسب مهامه" : ""}</p>
          {!rows.length ? <p className="daily-empty">{show === "all" ? `لا توجد مهام يوم ${shortDate(data.day)}.` : "لا شيء هنا."}</p> : null}
          <div className="daily-people">
            {rows.map((row) => <PersonRow key={`${row.key}|${show}`} row={row} data={data} client={client} filter={SHOW[show]} open={show !== "all" || !!person} />)}
          </div>
        </>
      ) : null}
    </section>
  );
}

function PersonRow({ row, data, client, filter, open }: { row: PersonDay; data: FollowedDay; client: DailyTasksClient; filter: (task: DailyTask) => boolean; open: boolean }) {
  const { counts } = row;
  return (
    <details className="daily-person" open={open}>
      <summary>
        <span className="daily-person-name"><strong>{row.name}</strong><small>{row.branch}{row.lastAt ? ` · آخر نشاط ${clock12(row.lastAt, data.timeZone)}` : ""}</small></span>
        {row.absent ? <span className="daily-state">{data.day === data.today ? "لم يحضر بعد" : "لم يسجل حضوره"}</span> : (
          <span className="daily-person-marks">
            {counts.late ? <span className="daily-state is-late">متأخر {counts.late}</span> : null}
            {counts.unable ? <span className="daily-state is-unable">تعذر {counts.unable}</span> : null}
            {counts.issues ? <span className="daily-state is-unable">خلل {counts.issues}</span> : null}
            <b>{counts.done} من {counts.total}{row.rate === null ? "" : ` · ${row.rate}%`}</b>
          </span>
        )}
        <ChevronDown aria-hidden="true" />
      </summary>
      <ul className="daily-list">
        {row.tasks.filter(filter).map((task) => <FollowedTask key={task.id} task={task} data={data} client={client} />)}
      </ul>
    </details>
  );
}

const ACTION_TEXT: Record<string, string> = {
  Draft: "حفظ مسودة", Done: "تم التنفيذ", Unable: "تعذر التنفيذ", Undo: "تراجع عن التسجيل", Upgrade: "تحدّثت من النموذج", Void: "أُلغيت من النموذج", Restore: "عادت من النموذج",
};

function FollowedTask({ task, data, client }: { task: DailyTask; data: FollowedDay; client: DailyTasksClient }) {
  const [events, setEvents] = useState<TaskEvent[] | string | null>(null);
  async function history() {
    if (events) { setEvents(null); return; }
    try { setEvents((await client.events(task.id!)).events); } catch (failure) { setEvents(failure instanceof Error ? failure.message : "تعذر تحميل السجل."); }
  }
  return (
    <li className={`daily-task is-${task.status.toLowerCase()}${task.late && isOpen(task) ? " is-late" : ""}`}>
      <div className="daily-task-main">
        <strong>{task.title}</strong>
        <span className="daily-task-facts"><span>{dueText(task, data.day, data.timeZone)}</span><TaskState task={task} />{task.issue ? <span className="daily-state is-unable">فيها خلل</span> : null}</span>
        {task.finishedAt ? <small>{task.doneBy} · {clock12(task.finishedAt, data.timeZone)}</small> : null}
        {task.reason ? <p className="daily-details">السبب: {task.reason}</p> : null}
        <TaskAnswers task={task} />
        {typeof events === "string" ? <p className="form-error">{events}</p> : events ? (
          <ol className="daily-events">{events.length ? events.map((entry) => <li key={entry.id}>{stampIn(entry.at, data.timeZone)} · {ACTION_TEXT[entry.action] ?? entry.action} · {entry.by}{entry.action === "Unable" && entry.after ? `: ${entry.after}` : ""}</li>) : <li>لا حركة بعد.</li>}</ol>
        ) : null}
      </div>
      <button type="button" className="daily-action is-undo" aria-expanded={events !== null} aria-label={`سجل ${task.title}`} onClick={() => void history()}>السجل</button>
    </li>
  );
}
