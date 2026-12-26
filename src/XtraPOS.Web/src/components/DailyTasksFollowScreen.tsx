import { BarChart3, ChevronDown, Plus, RefreshCw } from "lucide-react";
import { useCallback, useEffect, useMemo, useState } from "react";
import { createDailyTasksClient, type DailyTask, type DailyTasksClient, type FollowedDay, type TaskEvent } from "../api/dailyTasks";
import { clock12, stampIn } from "../attendance/attendanceRules";
import { completion, countTasks, dueText, isOpen, peopleOf, PRIORITY_TEXT, type PersonDay } from "../dailyTasks/taskRules";
import { shortDate } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { AbsentTools, DecisionButtons, ShiftSummary, UrgentDialog } from "./DailyTaskDecisions";
import { TaskAnswers, TaskState } from "./DailyTasks";
import { DailyTasksReportScreen } from "./DailyTasksReportScreen";
import { DateInput } from "./DateInput";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { SuccessToast, type SuccessNotice } from "./SuccessToast";
import { TaskFileThumb } from "./TaskMedia";
import { Waiting } from "./Waiting";
import "./attendance.css";
import "./dailyTasks.css";

type Show = "all" | "waiting" | "returned" | "late" | "unable" | "issue" | "left" | "done";
const SHOW: Record<Show, (task: DailyTask) => boolean> = {
  all: () => true,
  done: (task) => task.status === "Done" && task.review !== "Waiting" && task.review !== "Rejected",
  waiting: (task) => task.review === "Waiting",
  returned: (task) => task.review === "Returned" && isOpen(task),
  left: isOpen,
  late: (task) => isOpen(task) && task.late,
  unable: (task) => task.status === "Unable",
  issue: (task) => task.issue || task.review === "Rejected",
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
  const [urgent, setUrgent] = useState(false);
  const [report, setReport] = useState(false);
  const [toast, setToast] = useState<SuccessNotice | null>(null);
  const changed = (next: FollowedDay, title: string) => { setData(next); setToast({ id: Date.now(), title }); };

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

  if (report) return <DailyTasksReportScreen session={session} onBack={() => setReport(false)} />;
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
            {tile("done", "المنجزة", counts.accepted, "is-done")}
            {tile("waiting", "بانتظار الاعتماد", counts.waiting, "is-review")}
            {tile("left", "المتبقية", counts.left)}
            {tile("late", "المتأخرة", counts.late, "is-late")}
            {tile("returned", "أُعيدت للتصحيح", counts.returned, "is-unable")}
            {tile("unable", "تعذر تنفيذها", counts.unable, "is-unable")}
            {tile("issue", "خلل أو رفض", counts.issues, "is-unable")}
          </div>
          <p className="daily-rate">نسبة الإنجاز: <b>{rate === null ? "لا ينطبق" : `${rate}%`}</b>{rate === null ? "" : ` (${counts.accepted} من ${counts.total} حسب الأوزان)`}{counts.exempt ? ` · معفاة: ${counts.exempt}` : ""}{data.absent.length ? " · من لم يسجل حضوره لا تُحسب مهامه" : ""}</p>
          <div className="daily-setup-new">
            {data.enabled && data.day === data.today ? <button type="button" className="ghost-button" onClick={() => setUrgent(true)}><Plus aria-hidden="true" />مهمة طارئة</button> : null}
            <button type="button" className="ghost-button" onClick={() => setReport(true)}><BarChart3 aria-hidden="true" />تقارير المهمات</button>
          </div>
          {!rows.length ? <p className="daily-empty">{show === "all" ? `لا توجد مهام يوم ${shortDate(data.day)}.` : "لا شيء هنا."}</p> : null}
          <div className="daily-people">
            {rows.map((row) => <PersonRow key={`${row.key}|${show}`} row={row} data={data} client={client} filter={SHOW[show]} open={show !== "all" || !!person} onChanged={changed} />)}
          </div>
        </>
      ) : null}
      {urgent && data ? <UrgentDialog client={client} data={data} onCancel={() => setUrgent(false)} onSaved={(next) => { setUrgent(false); changed(next, "أُضيفت المهمة الطارئة"); }} /> : null}
      <SuccessToast notice={toast} onClose={() => setToast(null)} />
    </section>
  );
}

function PersonRow({ row, data, client, filter, open, onChanged }: { row: PersonDay; data: FollowedDay; client: DailyTasksClient; filter: (task: DailyTask) => boolean; open: boolean; onChanged: (day: FollowedDay, done: string) => void }) {
  const { counts } = row;
  return (
    <details className="daily-person" open={open}>
      <summary>
        <span className="daily-person-name"><strong>{row.name}</strong><small>{row.branch}{row.lastAt ? ` · آخر نشاط ${clock12(row.lastAt, data.timeZone)}` : ""}</small></span>
        {row.absent ? <span className="daily-state">{data.day === data.today ? "لم يحضر بعد" : "لم يسجل حضوره"}</span> : (
          <span className="daily-person-marks">
            {counts.waiting ? <span className="daily-state is-draft">للاعتماد {counts.waiting}</span> : null}
            {counts.late ? <span className="daily-state is-late">متأخر {counts.late}</span> : null}
            {counts.unable ? <span className="daily-state is-unable">تعذر {counts.unable}</span> : null}
            {counts.issues ? <span className="daily-state is-unable">خلل {counts.issues}</span> : null}
            <b>{counts.accepted} من {counts.total}{row.rate === null ? "" : ` · ${row.rate}%`}</b>
          </span>
        )}
        <ChevronDown aria-hidden="true" />
      </summary>
      {row.shared ? null : row.absent ? (data.day === data.today ? <AbsentTools row={row} data={data} client={client} onChanged={onChanged} /> : null) : <ShiftSummary row={row} data={data} client={client} onChanged={onChanged} />}
      <ul className="daily-list">
        {row.tasks.filter(filter).map((task) => <FollowedTask key={task.id} task={task} data={data} client={client} onChanged={onChanged} />)}
      </ul>
    </details>
  );
}

const ACTION_TEXT: Record<string, string> = {
  Draft: "حفظ مسودة", Done: "تم التنفيذ", Unable: "تعذر التنفيذ", Undo: "تراجع عن التسجيل", Upgrade: "تحدّثت من النموذج", Void: "أُلغيت من النموذج", Restore: "عادت من النموذج",
  Approve: "اعتُمدت", Return: "أُعيدت للتصحيح", Reject: "رُفضت", Exempt: "إعفاء", Unexempt: "أُلغي الإعفاء", Postpone: "تأجيل", Reassign: "نقل",
};

function FollowedTask({ task, data, client, onChanged }: { task: DailyTask; data: FollowedDay; client: DailyTasksClient; onChanged: (day: FollowedDay, done: string) => void }) {
  const load = (id: string, thumb: boolean) => client.file(id, thumb, true);
  const [deciding, setDeciding] = useState(false);
  const review = task.review === "Waiting";
  const [events, setEvents] = useState<TaskEvent[] | string | null>(null);
  async function history() {
    if (events) { setEvents(null); return; }
    try { setEvents((await client.events(task.id!)).events); } catch (failure) { setEvents(failure instanceof Error ? failure.message : "تعذر تحميل السجل."); }
  }
  return (
    <li className={`daily-task is-followed is-${task.status.toLowerCase()}${task.late && isOpen(task) ? " is-late" : ""}`}>
      <div className="daily-task-main">
        <strong>{task.title}</strong>
        <span className="daily-task-facts"><span>{dueText(task, data.day, data.timeZone)}</span><TaskState task={task} />{task.issue ? <span className="daily-state is-unable">فيها خلل</span> : null}{task.insteadOf ? <span>بدلاً من {task.insteadOf}</span> : null}</span>
        {task.finishedAt ? <small>{task.doneBy} · {clock12(task.finishedAt, data.timeZone)}{task.sentAt ? ` · بلا اتصال، وصلت ${clock12(task.sentAt, data.timeZone)}` : ""}</small> : null}
        {task.reviewedBy ? <small className={task.review === "Approved" ? undefined : "daily-note"}>{task.review === "Approved" ? "اعتمدها: " : ""}{task.reviewedBy}{task.reviewNote ? `: ${task.reviewNote}` : ""}</small> : null}
        {task.reason ? <p className="daily-details">السبب: {task.reason}</p> : null}
        <TaskAnswers task={task} load={load} />
        {review || deciding ? <DecisionButtons key={task.version} task={task} data={data} client={client} onChanged={onChanged} /> : null}
        {typeof events === "string" ? <p className="form-error">{events}</p> : events ? (
          <ol className="daily-events">{events.length ? events.map((entry) => <li key={entry.id}>{stampIn(entry.at, data.timeZone)} · {ACTION_TEXT[entry.action] ?? entry.action} · {entry.by}{entry.after ? `: ${entry.after}` : ""}{entry.files?.length ? <span className="daily-thumbs">{entry.files.map((id, index) => { const file = task.files?.find((one) => one.id === id); return file ? <TaskFileThumb key={id} file={file} label={`ملف المحاولة ${index + 1}`} load={load} /> : null; })}</span> : null}</li>) : <li>لا حركة بعد.</li>}</ol>
        ) : null}
      </div>
      <div className="daily-side">
        {review ? null : <button type="button" className="daily-action is-undo" aria-expanded={deciding} aria-label={`إجراء ${task.title}`} onClick={() => setDeciding(!deciding)}>إجراء</button>}
        <button type="button" className="daily-action is-undo" aria-expanded={events !== null} aria-label={`سجل ${task.title}`} onClick={() => void history()}>السجل</button>
      </div>
    </li>
  );
}
