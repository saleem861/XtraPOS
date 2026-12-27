import { useRef, useState } from "react";
import { DailyTaskError, type DailyTask, type DailyTasksClient, type DecisionKind, type FollowedDay } from "../api/dailyTasks";
import { clock12 } from "../attendance/attendanceRules";
import { isOpen, tasksWord, type PersonDay } from "../dailyTasks/taskRules";
import { Dialog } from "./AttendanceDialogs";

const TEXT: Record<DecisionKind, { button: string; title: string; note: string; done: string; danger?: boolean }> = {
  approve: { button: "اعتماد", title: "اعتماد المهمة", note: "", done: "اعتُمدت المهمة" },
  return: { button: "إعادة للتصحيح", title: "إعادة للتصحيح", note: "ما المطلوب تصحيحه؟", done: "أُعيدت للتصحيح" },
  reject: { button: "رفض", title: "رفض المهمة", note: "سبب الرفض", done: "رُفضت المهمة", danger: true },
  reassign: { button: "نقل لموظف آخر", title: "نقل المهمة", note: "سبب النقل", done: "نُقلت المهمة" },
  postpone: { button: "تأجيل", title: "تأجيل المهمة", note: "سبب التأجيل", done: "تأجلت المهمة" },
  exempt: { button: "إعفاء", title: "إعفاء من المهمة", note: "سبب الإعفاء", done: "أُعفي من المهمة" },
  unexempt: { button: "إلغاء الإعفاء", title: "إلغاء الإعفاء", note: "", done: "أُلغي الإعفاء" },
};

/** القرارات الممكنة على المهمة في حالتها هذه. الخادم يتحقق منها مرة أخرى. */
export function decisionsFor(task: DailyTask): DecisionKind[] {
  if (task.status === "Exempt") return ["unexempt"];
  if (task.review === "Waiting") return ["approve", "return", "reject"];
  if (task.status === "Done") return ["return", ...(task.review === "Rejected" ? [] : ["reject" as const])];
  if (task.status === "Unable") return ["return", "exempt"];
  return isOpen(task) && !task.locked ? ["reassign", "postpone", "exempt"] : isOpen(task) ? ["exempt"] : [];
}

export function DecisionButtons({ task, data, client, onChanged }: { task: DailyTask; data: FollowedDay; client: DailyTasksClient; onChanged: (day: FollowedDay, done: string) => void }) {
  const [asking, setAsking] = useState<DecisionKind | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  // المعرّف يبقى حتى يصل رد: إعادة الضغط بعد انقطاع لا تكرر القرار.
  const key = useRef(crypto.randomUUID());

  async function decide(action: DecisionKind, more: { note?: string; employeeId?: string; time?: string } = {}): Promise<string> {
    if (busy) return "";
    setBusy(true);
    setError("");
    try {
      const next = await client.decide(task.id!, { action, key: key.current, version: task.version, ...more });
      key.current = crypto.randomUUID();
      setAsking(null);
      onChanged(next, TEXT[action].done);
      return "";
    } catch (failure) {
      if (failure instanceof DailyTaskError && failure.status > 0) key.current = crypto.randomUUID();
      return failure instanceof Error ? failure.message : "تعذر تنفيذ القرار.";
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="daily-decisions">
      {decisionsFor(task).map((action) => (
        <button key={action} type="button" className={action === "approve" ? "primary-button" : `ghost-button${TEXT[action].danger ? " is-danger" : ""}`} disabled={busy}
          onClick={async () => { if (TEXT[action].note) setAsking(action); else setError(await decide(action)); }}>{TEXT[action].button}</button>
      ))}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {asking ? <DecisionDialog action={asking} task={task} data={data} busy={busy} onCancel={() => setAsking(null)} onSave={(more) => decide(asking, more)} /> : null}
    </div>
  );
}

function DecisionDialog({ action, task, data, busy, onCancel, onSave }: {
  action: DecisionKind; task: DailyTask; data: FollowedDay; busy: boolean; onCancel: () => void; onSave: (more: { note: string; employeeId?: string; time?: string }) => Promise<string>;
}) {
  const [note, setNote] = useState("");
  const [employeeId, setEmployeeId] = useState("");
  const [time, setTime] = useState("");
  const [error, setError] = useState("");
  const text = TEXT[action];
  const today = data.day === data.today;
  const ready = !!note.trim() && (action !== "reassign" || !!employeeId) && (action !== "postpone" || !!time);
  return (
    <Dialog title={text.title} onCancel={onCancel}>
      <form className="daily-dialog" onSubmit={async (event) => { event.preventDefault(); if (ready) setError(await onSave({ note: note.trim(), employeeId: employeeId || undefined, time: time || undefined })); }}>
        <p className="daily-details">«{task.title}»{task.employeeName ? ` · ${task.employeeName}` : " · مهمة جماعية"}</p>
        {action === "reassign" ? (
          <label className="daily-field"><span>إلى</span>
            <select value={employeeId} onChange={(event) => setEmployeeId(event.target.value)}><option value="">اختر الموظف</option>{data.staff.filter((person) => person.id !== task.employeeId).map((person) => <option key={person.id} value={person.id}>{person.name}</option>)}</select></label>
        ) : null}
        {action === "postpone" || (action === "return" && today) ? (
          <label className="daily-field"><span>{action === "postpone" ? "الوقت الجديد" : "تُصحَّح قبل الساعة (اختياري)"}</span><input type="time" value={time} onChange={(event) => setTime(event.target.value)} /></label>
        ) : null}
        <label className="daily-field"><span>{text.note}</span><textarea maxLength={500} value={note} onChange={(event) => setNote(event.target.value)} /></label>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="attendance-dialog-actions">
          <button type="submit" className={`primary-button${text.danger ? " is-danger" : ""}`} disabled={busy || !ready}>{busy ? "جاري الحفظ…" : text.button}</button>
          <button type="button" className="ghost-button" disabled={busy} onClick={onCancel}>إلغاء</button>
        </div>
      </form>
    </Dialog>
  );
}

/** مهمة طارئة لليوم: لموظف واحد أو للفرع كله. */
export function UrgentDialog({ client, data, onCancel, onSaved }: { client: DailyTasksClient; data: FollowedDay; onCancel: () => void; onSaved: (day: FollowedDay) => void }) {
  const [title, setTitle] = useState("");
  const [details, setDetails] = useState("");
  const [to, setTo] = useState("");
  const [time, setTime] = useState("");
  const [photo, setPhoto] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [key] = useState(() => crypto.randomUUID());
  async function save() {
    if (busy) return;
    setBusy(true);
    setError("");
    try {
      const [kind, id] = to.split(":");
      onSaved(await client.urgent({ key, title: title.trim(), details: details.trim() || undefined, employeeId: kind === "staff" ? id : undefined, branchId: kind === "branch" ? id : undefined, time: time || undefined, photo, high: true }));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر حفظ المهمة.");
      setBusy(false);
    }
  }
  return (
    <Dialog title="مهمة طارئة لليوم" onCancel={onCancel}>
      <form className="daily-dialog" onSubmit={(event) => { event.preventDefault(); if (title.trim() && to) void save(); }}>
        <label className="daily-field"><span>المهمة</span><input maxLength={150} value={title} onChange={(event) => setTitle(event.target.value)} /></label>
        <label className="daily-field"><span>لمن</span>
          <select value={to} onChange={(event) => setTo(event.target.value)}><option value="">اختر</option>
            <optgroup label="موظف">{data.staff.map((person) => <option key={person.id} value={`staff:${person.id}`}>{person.name}</option>)}</optgroup>
            <optgroup label="الفرع كله، ينفذها أحدهم">{data.branches.map((branch) => <option key={branch.id} value={`branch:${branch.id}`}>{branch.name}</option>)}</optgroup></select></label>
        <label className="daily-field"><span>قبل الساعة (اختياري)</span><input type="time" value={time} onChange={(event) => setTime(event.target.value)} /></label>
        <label className="daily-field"><span>تعليمات (اختياري)</span><textarea maxLength={1000} value={details} onChange={(event) => setDetails(event.target.value)} /></label>
        <div className="daily-field-flags"><label><input type="checkbox" checked={photo} onChange={(event) => setPhoto(event.target.checked)} />تحتاج صورة</label></div>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="attendance-dialog-actions">
          <button type="submit" className="primary-button" disabled={busy || !title.trim() || !to}>{busy ? "جاري الحفظ…" : "إضافة"}</button>
          <button type="button" className="ghost-button" disabled={busy} onClick={onCancel}>إلغاء</button>
        </div>
      </form>
    </Dialog>
  );
}

const failureText = (failure: unknown) => (failure instanceof Error && failure.message ? failure.message : "تعذر تنفيذ القرار.");

/** معرّف الطلب يبقى حتى يرد الخادم: إعادة الضغط بعد انقطاع لا تكرر القرار. */
function useOnce<T>(send: (key: string, input: T) => Promise<FollowedDay>, onDone: (day: FollowedDay) => void) {
  const key = useRef(crypto.randomUUID());
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  async function run(input: T) {
    if (busy) return;
    setBusy(true);
    setError("");
    try {
      const next = await send(key.current, input);
      key.current = crypto.randomUUID();
      onDone(next);
    } catch (failure) {
      if (failure instanceof DailyTaskError && failure.status > 0) key.current = crypto.randomUUID();
      setError(failureText(failure));
    } finally {
      setBusy(false);
    }
  }
  return { busy, error, run };
}

/** الغائب وله مهام اليوم: تنتقل كلها لبديل، أو يُعفى منها، بقرار واحد. */
export function AbsentTools({ row, data, client, onChanged }: { row: PersonDay; data: FollowedDay; client: DailyTasksClient; onChanged: (day: FollowedDay, done: string) => void }) {
  const [asking, setAsking] = useState<"move" | "exempt" | null>(null);
  const [toId, setToId] = useState("");
  const [note, setNote] = useState("");
  const left = row.tasks.filter(isOpen).length;
  const { busy, error, run } = useOnce<{ toId?: string; note?: string }>(
    (key, input) => client.absent({ key, fromId: row.key, ...input }),
    (next) => { onChanged(next, asking === "move" ? "نُقلت مهامه" : "أُعفي من مهام اليوم"); setAsking(null); });
  if (!left) return null;
  return (
    <div className="daily-person-tools">
      <span>لم يحضر، وله {tasksWord(left)} اليوم.</span>
      <button type="button" className="ghost-button" onClick={() => setAsking("move")}>نقل مهامه لموظف آخر</button>
      <button type="button" className="ghost-button" onClick={() => setAsking("exempt")}>إعفاؤه من مهام اليوم</button>
      {asking ? (
        <Dialog title={asking === "move" ? `نقل مهام ${row.name}` : `إعفاء ${row.name} من مهام اليوم`} onCancel={() => setAsking(null)}>
          <form className="daily-dialog" onSubmit={(event) => { event.preventDefault(); if (asking === "exempt" || toId) void run({ toId: asking === "move" ? toId : undefined, note: note.trim() || undefined }); }}>
            <p className="daily-details">{asking === "move" ? `${tasksWord(left)} لم تُنفذ تنتقل كلها، ويبقى في السجل أنها كانت له.` : `${tasksWord(left)} لم تُنفذ تخرج من نسبة الإنجاز، ويبقى سببها في السجل.`}</p>
            {asking === "move" ? (
              <label className="daily-field"><span>إلى</span>
                <select value={toId} onChange={(event) => setToId(event.target.value)}><option value="">اختر الموظف</option>{data.staff.filter((person) => person.id !== row.key).map((person) => <option key={person.id} value={person.id}>{person.name}</option>)}</select></label>
            ) : null}
            <label className="daily-field"><span>السبب (اختياري)</span><input maxLength={500} placeholder="غائب اليوم" value={note} onChange={(event) => setNote(event.target.value)} /></label>
            {error ? <p className="form-error" role="alert">{error}</p> : null}
            <div className="attendance-dialog-actions">
              <button type="submit" className="primary-button" disabled={busy || (asking === "move" && !toId)}>{busy ? "جاري الحفظ…" : asking === "move" ? "نقل المهام" : "إعفاء"}</button>
              <button type="button" className="ghost-button" disabled={busy} onClick={() => setAsking(null)}>إلغاء</button>
            </div>
          </form>
        </Dialog>
      ) : null}
    </div>
  );
}

/** ملخص وردية الموظف بدل تصوير الورقة: أرقامها، ثم اعتماد المسؤول أو طلب تصحيح. */
export function ShiftSummary({ row, data, client, onChanged }: { row: PersonDay; data: FollowedDay; client: DailyTasksClient; onChanged: (day: FollowedDay, done: string) => void }) {
  const [asking, setAsking] = useState(false);
  const [note, setNote] = useState("");
  const review = data.shifts?.find((entry) => entry.id === row.key);
  const out = data.left?.find((entry) => entry.id === row.key);
  const { busy, error, run } = useOnce<{ action: "approve" | "return"; note?: string }>(
    (key, input) => client.reviewShift({ key, employeeId: row.key, day: data.day, version: review?.version ?? 0, ...input }),
    (next) => { onChanged(next, asking ? "طُلب التصحيح" : "اعتُمد ملخص الوردية"); setAsking(false); setNote(""); });
  // قبل خروجه الأرقام ما زالت تتغير. بلا «دوامي» لا يُعرف خروجه، فالقرار للمسؤول.
  if (data.attendance !== false && !data.ended && data.day === data.today && !out) return null;
  const { counts } = row;
  const doneLate = row.tasks.filter((task) => task.status === "Done" && task.late).length;
  const facts = [
    `أنجز ${counts.done} من ${counts.total}`, ...(doneLate ? [`منها متأخرة ${doneLate}`] : []), ...(counts.left ? [`لم تُنفذ ${counts.left}`] : []), ...(counts.unable ? [`تعذر ${counts.unable}`] : []),
    ...(counts.issues ? [`خلل ${counts.issues}`] : []), ...(counts.waiting ? [`بانتظار الاعتماد ${counts.waiting}`] : []), ...(counts.exempt ? [`معفاة ${counts.exempt}`] : []),
  ];
  const approved = review?.state === "Approved" && !review.changed;
  return (
    <div className={`daily-shift${approved ? " is-done" : ""}`}>
      <div>
        <strong>ملخص الوردية{out ? ` · خرج ${clock12(out.at, data.timeZone)}` : ""}</strong>
        <span>{facts.join(" · ")}</span>
        {review?.state === "Approved" ? <small className={review.changed ? "daily-note" : undefined}>{review.changed ? `تغيّرت الأرقام بعد أن اعتمده ${review.by}. راجعه من جديد.` : `اعتمده ${review.by}`}</small> : null}
        {review?.state === "Returned" ? <small className="daily-note">{review.by} طلب تصحيحاً: {review.note} · بانتظار الموظف</small> : null}
        {review?.state === "Answered" ? <small className="daily-note">أنهى الموظف التصحيح الذي طلبه {review.by}: {review.note}</small> : null}
        {error && !asking ? <p className="form-error" role="alert">{error}</p> : null}
      </div>
      <div className="daily-shift-actions">
        {approved ? null : <button type="button" className="primary-button" disabled={busy} onClick={() => void run({ action: "approve" })}>اعتماد الملخص</button>}
        {review?.state === "Returned" ? null : <button type="button" className="ghost-button" disabled={busy} onClick={() => setAsking(true)}>طلب تصحيح</button>}
      </div>
      {asking ? (
        <Dialog title={`طلب تصحيح من ${row.name}`} onCancel={() => setAsking(false)}>
          <form className="daily-dialog" onSubmit={(event) => { event.preventDefault(); if (note.trim()) void run({ action: "return", note: note.trim() }); }}>
            <label className="daily-field"><span>ما المطلوب تصحيحه؟</span><textarea maxLength={500} value={note} onChange={(event) => setNote(event.target.value)} /></label>
            <p className="daily-details">يصله الطلب على بطاقة مهامه. لإعادة مهمة بعينها استعمل «إجراء» على المهمة نفسها.</p>
            {error ? <p className="form-error" role="alert">{error}</p> : null}
            <div className="attendance-dialog-actions">
              <button type="submit" className="primary-button" disabled={busy || !note.trim()}>{busy ? "جاري الحفظ…" : "طلب تصحيح"}</button>
              <button type="button" className="ghost-button" disabled={busy} onClick={() => setAsking(false)}>إلغاء</button>
            </div>
          </form>
        </Dialog>
      ) : null}
    </div>
  );
}
