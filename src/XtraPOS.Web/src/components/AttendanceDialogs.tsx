import { Paperclip, X } from "lucide-react";
import { useEffect, useState, type ReactNode } from "react";
import { createPortal } from "react-dom";
import type { AttendanceClient, AttendancePeriod, AttendanceRequest, CorrectionInput, DecisionInput, ManagedAttendance, ManualInput, MyAttendance, PunchInput, RequestKind } from "../api/attendance";
import { clock, clock12, isOn, KIND_TEXT, requestedText, spanText, stampIn, startPending, weekday } from "../attendance/attendanceRules";
import { fileText } from "../attendance/punchProof";
import { formatDate, shortDate } from "../dateFormat";
import { DateInput } from "./DateInput";
import "./attendance.css";
import { WaitingText } from "./Waiting";

const failureText = (failure: unknown) => (failure instanceof Error && failure.message ? failure.message : "تعذر الحفظ.");
const timeOf = (value: string | null | undefined, timeZone: string) => (value ? clock(value, timeZone) : "");

/** خانة وقت: النقر في أي مكان يفتح المنتقي (شاشات اللمس بلا لوحة مفاتيح). */
function TimeField({ label, value, onChange }: { label: string; value: string; onChange: (value: string) => void }) {
  return (
    <label>{label}
      <input
        type="time"
        value={value}
        onChange={(event) => onChange(event.target.value)}
        onClick={(event) => { try { (event.currentTarget as HTMLInputElement & { showPicker?: () => void }).showPicker?.(); } catch { /* غير مدعوم */ } }}
      />
    </label>
  );
}

/** `closable`: رأس ثابت فيه × لنافذة طويلة للاطلاع لا أزرار في آخرها. */
export function Dialog({ title, closable, onCancel, children }: { title: string; closable?: boolean; onCancel: () => void; children: ReactNode }) {
  useEffect(() => {
    const close = (event: KeyboardEvent) => { if (event.key === "Escape") onCancel(); };
    window.addEventListener("keydown", close);
    return () => window.removeEventListener("keydown", close);
  }, [onCancel]);
  return createPortal(
    <div className="modal-backdrop attendance-backdrop" role="presentation">
      <section className="modal-card attendance-dialog" role="dialog" aria-modal="true" aria-label={title} dir="rtl">
        {closable ? (
          <header className="attendance-dialog-head">
            <h2>{title}</h2>
            <button type="button" aria-label="إغلاق" onClick={onCancel}><X aria-hidden="true" /></button>
          </header>
        ) : <h2>{title}</h2>}
        {children}
      </section>
    </div>,
    document.body,
  );
}

/** حفظ واحد في كل مرة، ورسالة الخطأ داخل النافذة. */
export function useSaving() {
  const [saving, setSaving] = useState(false);
  const [error, setError] = useState("");
  async function run(action: () => Promise<unknown>) {
    if (saving) return;
    setSaving(true);
    setError("");
    try {
      await action();
    } catch (failure) {
      setError(failureText(failure));
    } finally {
      setSaving(false);
    }
  }
  return { saving, error, setError, run };
}

export function AttendanceConfirmDialog({ title, onCancel, onConfirm }: { title: string; onCancel: () => void; onConfirm: () => void }) {
  return (
    <Dialog title={title} onCancel={onCancel}>
      <div className="attendance-dialog-actions">
        <button type="button" className="primary-button" autoFocus onClick={onConfirm}>نعم</button>
        <button type="button" className="ghost-button" onClick={onCancel}>رجوع</button>
      </div>
    </Dialog>
  );
}

const FORGOT_OPTIONS: { kind: RequestKind; setting: string; label: string }[] = [
  { kind: "In", setting: "forgotRequests", label: "نسيت تسجيل الحضور" },
  { kind: "Out", setting: "forgotRequests", label: "نسيت تسجيل الانصراف" },
  { kind: "Both", setting: "forgotRequests", label: "نسيت تسجيل الحضور والانصراف" },
  { kind: "Fix", setting: "fixRequests", label: "أريد تصحيح وقت مسجل" },
];

/** «نسيت التسجيل؟»: السؤال أولاً، ثم خانات الاختيار فقط. `period`: تصحيح سجل بعينه من «سجل دوامي». */
export function ForgotDialog({ mine, initialKind = "", initialTime = "", title, period, retry, onCancel, onSubmit }: {
  mine: MyAttendance;
  initialKind?: RequestKind | "";
  /** تسجيل رُفض الآن: وقته جاهز، والموظف يؤكد فقط. */
  initialTime?: string;
  title?: string;
  period?: AttendancePeriod;
  /** طلب مرفوض أو ملغى يُعاد تقديمه بقيمه. */
  retry?: AttendanceRequest;
  onCancel: () => void;
  onSubmit: (input: CorrectionInput) => Promise<void>;
}) {
  const { settings, timeZone, periods } = mine;
  const options = FORGOT_OPTIONS.filter((option) => isOn(settings, option.setting));
  const [kind, setKind] = useState<RequestKind | "">(retry?.kind ?? initialKind);
  const [date, setDate] = useState(retry?.workDate ?? period?.workDate ?? mine.today);
  const [chosenId, setChosenId] = useState(retry?.attendanceId ?? period?.id ?? "");
  const [inTime, setInTime] = useState(retry ? timeOf(retry.newIn, timeZone) : initialKind === "In" ? initialTime : "");
  const [outTime, setOutTime] = useState(retry ? timeOf(retry.newOut, timeZone) : initialKind === "Out" ? initialTime : "");
  const [reason, setReason] = useState(retry?.reason ?? "");
  const [evidence, setEvidence] = useState("");
  const { saving, error, setError, run } = useSaving();

  const ofDay = periods.filter((entry) => entry.workDate === date);
  const target = kind === "Fix" ? period ?? ofDay.find((entry) => entry.id === chosenId) ?? (ofDay.length === 1 ? ofDay[0] : undefined) : undefined;
  const targetId = target?.id;
  // التصحيح يبدأ من الأوقات المسجلة، فيُعدَّل الخطأ وحده.
  useEffect(() => {
    if (kind !== "Fix" || retry) return;
    setInTime(timeOf(target?.inAt, timeZone));
    setOutTime(timeOf(target?.outAt, timeZone));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [kind, targetId, timeZone]);

  const needsIn = kind === "In" || kind === "Both" || kind === "Fix";
  const needsOut = kind === "Out" || kind === "Both" || kind === "Fix";
  const nextDay = needsIn && needsOut && !!inTime && !!outTime && outTime <= inTime;

  function submit() {
    if (!kind) return;
    const changedIn = needsIn && inTime !== (kind === "Fix" ? timeOf(target?.inAt, timeZone) : "") ? inTime : "";
    const changedOut = needsOut && outTime !== (kind === "Fix" ? timeOf(target?.outAt, timeZone) : "") ? outTime : "";
    if (kind === "Fix" ? !changedIn && !changedOut : (needsIn && !inTime) || (needsOut && !outTime)) {
      setError(kind === "Fix" ? "عدّل الوقت الخطأ ثم أرسل الطلب." : "أدخل الوقت.");
      return;
    }
    if (isOn(settings, "requireReason") && !reason.trim()) { setError("اكتب سبب الطلب."); return; }
    if (isOn(settings, "requireEvidence") && !evidence) { setError("أرفق صورة الإثبات."); return; }
    void run(() => onSubmit({
      kind,
      attendanceId: target?.id ?? (kind === "Fix" || kind === "Out" ? retry?.attendanceId ?? undefined : undefined),
      date,
      inTime: changedIn || undefined,
      outTime: changedOut || undefined,
      reason: reason.trim() || undefined,
      evidence: evidence || undefined,
    }));
  }

  return (
    <Dialog title={title ?? (period ? `تصحيح دوام ${weekday(period.workDate)} ${shortDate(period.workDate)}` : "نسيت التسجيل؟")} onCancel={onCancel}>
      <form onSubmit={(event) => { event.preventDefault(); submit(); }}>
        {period || title ? null : (
          <fieldset className="attendance-options">
            <legend>ما الذي نسيت تسجيله؟</legend>
            {options.map((option) => (
              <label key={option.kind} className={kind === option.kind ? "is-selected" : undefined}>
                <input type="radio" name="attendance-kind" checked={kind === option.kind} onChange={() => { setKind(option.kind); setInTime(""); setOutTime(""); setError(""); }} />
                <span>{option.label}</span>
              </label>
            ))}
          </fieldset>
        )}
        {kind ? (
          <div className="attendance-fields">
            {period ? null : <label className="is-wide">التاريخ<DateInput value={date} max={mine.today} onChange={(event) => { setDate(event.target.value); setChosenId(""); }} /></label>}
            {kind === "Fix" && !period && ofDay.length > 1 ? (
              <label className="is-wide">الفترة
                <select value={chosenId} onChange={(event) => setChosenId(event.target.value)}>
                  <option value="">اختر الفترة</option>
                  {ofDay.map((entry) => <option key={entry.id} value={entry.id}>{spanText(entry.inAt, entry.outAt, timeZone)}</option>)}
                </select>
              </label>
            ) : null}
            {needsIn ? <TimeField label="وقت الحضور" value={inTime} onChange={setInTime} /> : null}
            {needsOut ? <TimeField label="وقت الانصراف" value={outTime} onChange={setOutTime} /> : null}
            {nextDay && isOn(settings, "overnight") ? <p className="attendance-hint">الانصراف في اليوم التالي.</p> : null}
            <label className="is-wide">{isOn(settings, "requireReason") ? "السبب" : "السبب (اختياري)"}
              <input value={reason} maxLength={300} onChange={(event) => setReason(event.target.value)} />
            </label>
            {isOn(settings, "requireEvidence") ? (
              <label className="attendance-proof-button is-wide" data-done={!!evidence}><Paperclip aria-hidden="true" />{evidence ? "أُرفقت الصورة" : "إرفاق صورة إثبات"}
                <input type="file" accept="image/*" onChange={(event) => {
                  const file = event.target.files?.[0];
                  if (file) void run(async () => setEvidence(await fileText(file)));
                }} />
              </label>
            ) : null}
          </div>
        ) : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="attendance-dialog-actions">
          {kind ? <button type="submit" className="primary-button" disabled={saving}>{saving ? "جاري الإرسال…" : isOn(settings, "requireApproval") ? "إرسال الطلب" : "حفظ التصحيح"}</button> : null}
          <button type="button" className="ghost-button" onClick={onCancel}>رجوع</button>
        </div>
      </form>
    </Dialog>
  );
}

/** حضور جديد ودوام سابق بلا انصراف: لا يُفترض وقت، ولا يُمنع الحضور الجديد. */
export function PreviousShiftDialog({ previous, timeZone, canContinue, onCancel, onChoose }: {
  previous: { inAt: string; workDate: string };
  timeZone: string;
  canContinue: boolean;
  onCancel: () => void;
  onChoose: (input: Partial<PunchInput>) => Promise<void>;
}) {
  const [entering, setEntering] = useState(false);
  const [date, setDate] = useState(previous.workDate);
  const [time, setTime] = useState("");
  const { saving, error, setError, run } = useSaving();
  return (
    <Dialog title="لديك دوام سابق لم يتم تسجيل الانصراف منه" onCancel={onCancel}>
      <p>حضرت {weekday(previous.workDate)} {shortDate(previous.workDate)} الساعة {clock12(previous.inAt, timeZone)}. هل نسيت تسجيل الانصراف؟</p>
      {entering ? (
        <form onSubmit={(event) => {
          event.preventDefault();
          if (!time) { setError("أدخل وقت الانصراف السابق."); return; }
          void run(() => onChoose({ previous: "setOut", previousOutDate: date, previousOutTime: time }));
        }}>
          <div className="attendance-fields">
            <label>تاريخ الانصراف<DateInput value={date} min={previous.workDate} onChange={(event) => setDate(event.target.value)} /></label>
            <TimeField label="وقت الانصراف" value={time} onChange={setTime} />
          </div>
          {error ? <p className="form-error" role="alert">{error}</p> : null}
          <div className="attendance-dialog-actions">
            <button type="submit" className="primary-button" disabled={saving}>{saving ? "جاري الحفظ…" : "حفظ وتسجيل حضور جديد"}</button>
            <button type="button" className="ghost-button" onClick={() => setEntering(false)}>رجوع</button>
          </div>
        </form>
      ) : (
        <div className="attendance-choices">
          <button type="button" disabled={saving} onClick={() => setEntering(true)}>تسجيل وقت الانصراف السابق</button>
          {canContinue ? <button type="button" disabled={saving} onClick={() => void run(() => onChoose({ previous: "stillWorking" }))}>ما زلت على رأس العمل</button> : null}
          <button type="button" disabled={saving} onClick={() => void run(() => onChoose({ previous: "review" }))}>تسجيل حضور جديد وإرسال الدوام السابق للمراجعة</button>
          {error ? <p className="form-error" role="alert">{error}</p> : null}
          <button type="button" className="is-plain" onClick={onCancel}>رجوع</button>
        </div>
      )}
    </Dialog>
  );
}

/** صورة محفوظة على الخادم، لمن يحق له رؤيتها فقط. */
export function AttendanceImage({ load, alt }: { load: () => Promise<Blob>; alt: string }) {
  const [url, setUrl] = useState("");
  const [error, setError] = useState("");
  useEffect(() => {
    let made = "";
    let active = true;
    load().then(
      (blob) => { if (active) { made = URL.createObjectURL(blob); setUrl(made); } },
      (failure) => { if (active) setError(failureText(failure)); },
    );
    return () => { active = false; if (made) URL.revokeObjectURL(made); };
    // الصورة لا تتغير بعد حفظها.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  if (error) return <p className="attendance-hint">{error}</p>;
  return url ? <a className="attendance-image" href={url} target="_blank" rel="noreferrer"><img src={url} alt={alt} /></a> : <WaitingText className="attendance-hint">جاري تحميل الصورة…</WaitingText>;
}

/** مراجعة طلب: الأصل والمطلوب والسبب، ثم موافقة أو تعديل وموافقة أو رفض بسبب. */
export function ReviewDialog({ request, data, initialMode = "view", client, onCancel, onDecide }: {
  request: AttendanceRequest;
  data: ManagedAttendance;
  initialMode?: "view" | "reject";
  client: AttendanceClient;
  onCancel: () => void;
  onDecide: (input: DecisionInput) => Promise<void>;
}) {
  const zone = data.timeZone;
  const [mode, setMode] = useState<"view" | "edit" | "reject">(initialMode);
  const [inTime, setInTime] = useState(timeOf(request.newIn ?? request.oldIn, zone));
  const [outTime, setOutTime] = useState(timeOf(request.newOut ?? request.oldOut, zone));
  const [note, setNote] = useState("");
  const { saving, error, setError, run } = useSaving();
  const forgot = data.forgotThisMonth.find((row) => row.employeeId === request.employeeId)?.count ?? 0;
  const own = request.employeeId === data.selfId;
  // «موافقة المدير بعد المشرف»: المشرف يوافق كما هو، والتعديل والقرار الأخير للمدير.
  const first = !data.all && isOn(data.settings, "managerApproval") && isOn(data.settings, "requireApproval");
  const passed = first && !!request.firstApprovedByName;
  const hasOld = request.oldIn || request.oldOut;
  const opened = [...data.working, ...data.periods, ...data.incomplete].find((period) => period.id === request.attendanceId && startPending(period));

  return (
    <Dialog title={`${KIND_TEXT[request.kind]} – ${request.employeeName}`} onCancel={onCancel}>
      <dl className="attendance-review">
        <div><dt>اليوم</dt><dd>{weekday(request.workDate)} {formatDate(request.workDate)}</dd></div>
        <div><dt>الفرع</dt><dd>{request.branchName || "—"}</dd></div>
        <div><dt>المسجّل</dt><dd>{hasOld ? spanText(request.oldIn, request.oldOut, zone) : "لا يوجد"}</dd></div>
        <div className="is-main"><dt>المطلوب</dt><dd>{requestedText(request, zone)}</dd></div>
        <div className="is-wide"><dt>السبب</dt><dd>{request.reason || "لم يُكتب سبب"}</dd></div>
        <div><dt>وقت التقديم</dt><dd>{stampIn(request.createdAt, zone)}</dd></div>
        <div><dt>النسيان هذا الشهر</dt><dd>{forgot}</dd></div>
      </dl>
      {request.hasEvidence ? <AttendanceImage load={() => client.evidence(request.id)} alt="صورة الإثبات" /> : null}
      {request.firstApprovedByName ? <p className="attendance-hint">وافق {request.firstApprovedByName}، وينتظر الطلب موافقة المدير.</p> : null}
      {opened ? <p className="attendance-hint">{opened.outAt ? `انصرف ${clock(opened.outAt, zone)}، ولا تُحسب ساعاته قبل الموافقة.` : "على رأس العمل بناءً على هذا الطلب، ولا تُحسب ساعاته قبل الموافقة."}</p> : null}
      {own ? <p className="attendance-hint">هذا طلبك أنت، ويعتمده مسؤول آخر.</p> : null}
      {mode === "edit" ? (
        <div className="attendance-fields">
          {request.kind !== "Out" ? <TimeField label="وقت الحضور" value={inTime} onChange={setInTime} /> : null}
          {request.kind !== "In" ? <TimeField label="وقت الانصراف" value={outTime} onChange={setOutTime} /> : null}
        </div>
      ) : null}
      {mode === "reject" ? (
        <div className="attendance-fields">
          <label className="is-wide">سبب الرفض<input value={note} autoFocus maxLength={300} onChange={(event) => setNote(event.target.value)} /></label>
        </div>
      ) : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      <div className="attendance-dialog-actions">
        {own ? null : mode === "view" ? <>
          {passed ? null : <button type="button" className="primary-button" disabled={saving} onClick={() => void run(() => onDecide({ action: "approve" }))}>موافقة</button>}
          {first ? null : <button type="button" className="ghost-button" disabled={saving} onClick={() => setMode("edit")}>تعديل وموافقة</button>}
          <button type="button" className="ghost-button is-danger" disabled={saving} onClick={() => setMode("reject")}>رفض</button>
        </> : mode === "edit" ? (
          <button type="button" className="primary-button" disabled={saving} onClick={() => void run(() => onDecide({
            action: "approve",
            date: request.workDate,
            inTime: request.kind !== "Out" && inTime ? inTime : undefined,
            outTime: request.kind !== "In" && outTime ? outTime : undefined,
          }))}>موافقة بهذا الوقت</button>
        ) : (
          <button type="button" className="primary-button is-danger" disabled={saving} onClick={() => {
            if (!note.trim()) { setError("اكتب سبب الرفض ليعرفه الموظف."); return; }
            void run(() => onDecide({ action: "reject", note: note.trim() }));
          }}>تأكيد الرفض</button>
        )}
        <button type="button" className="ghost-button" onClick={() => (mode === "view" || initialMode === "reject" ? onCancel() : setMode("view"))}>رجوع</button>
      </div>
    </Dialog>
  );
}

/** حركة يدوية جديدة، أو تعديل فترة مسجلة. السبب إلزامي، والأصل يبقى في سجل التعديلات. */
export function PeriodDialog({ period, data, onCancel, onSave, onVoid }: {
  period?: AttendancePeriod;
  data: ManagedAttendance;
  onCancel: () => void;
  onSave: (input: ManualInput) => Promise<void>;
  onVoid: (id: string, reason: string) => Promise<void>;
}) {
  const zone = data.timeZone;
  const [employeeId, setEmployeeId] = useState("");
  const [branchId, setBranchId] = useState(data.branches.length === 1 ? data.branches[0].id : "");
  const [date, setDate] = useState(period?.workDate ?? data.today);
  const [inTime, setInTime] = useState(timeOf(period?.inAt, zone));
  const [outTime, setOutTime] = useState(timeOf(period?.outAt, zone));
  const [reason, setReason] = useState("");
  const { saving, error, setError, run } = useSaving();

  function withReason(action: (reason: string) => Promise<void>) {
    if (!reason.trim()) { setError("اكتب السبب. يبقى في سجل التعديلات."); return; }
    void run(() => action(reason.trim()));
  }

  return (
    <Dialog title={period ? `دوام ${period.employeeName} – ${shortDate(period.workDate)}` : "إضافة حركة يدوية"} onCancel={onCancel}>
      <form onSubmit={(event) => {
        event.preventDefault();
        if (!period && (!employeeId || !branchId)) { setError("اختر الموظف والفرع."); return; }
        if (!inTime) { setError("أدخل وقت الحضور."); return; }
        const changed = (value: string, old: string | null | undefined) => (value && value !== timeOf(old, zone) ? value : undefined);
        withReason((text) => onSave(period
          ? { attendanceId: period.id, date, inTime: changed(inTime, period.inAt), outTime: period.state === "Estimated" ? outTime || undefined : changed(outTime, period.outAt), reason: text }
          : { employeeId, branchId, date, inTime, outTime: outTime || undefined, reason: text }));
      }}>
        <div className="attendance-fields">
          {period ? null : <>
            <label className="is-wide">الموظف
              <select value={employeeId} onChange={(event) => {
                setEmployeeId(event.target.value);
                const home = data.employees.find((employee) => employee.id === event.target.value)?.branchId;
                if (home && data.branches.some((branch) => branch.id === home)) setBranchId(home);
              }}>
                <option value="">اختر الموظف</option>
                {data.employees.filter((employee) => employee.id !== data.selfId).map((employee) => <option key={employee.id} value={employee.id}>{employee.name}</option>)}
              </select>
            </label>
            <label>الفرع
              <select value={branchId} onChange={(event) => setBranchId(event.target.value)}>
                <option value="">اختر الفرع</option>
                {data.branches.map((branch) => <option key={branch.id} value={branch.id}>{branch.name}</option>)}
              </select>
            </label>
            <label>التاريخ<DateInput value={date} max={data.today} onChange={(event) => setDate(event.target.value)} /></label>
          </>}
          <TimeField label="وقت الحضور" value={inTime} onChange={setInTime} />
          <TimeField label="وقت الانصراف" value={outTime} onChange={setOutTime} />
          {period?.state === "Estimated" ? <p className="attendance-hint">أُغلق الدوام تلقائياً ووقت الانصراف تقديري. صححه أو احفظه كما هو لاعتماده.</p> : null}
          <label className="is-wide">السبب<input value={reason} maxLength={300} onChange={(event) => setReason(event.target.value)} /></label>
        </div>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="attendance-dialog-actions">
          <button type="submit" className="primary-button" disabled={saving}>{saving ? "جاري الحفظ…" : "حفظ"}</button>
          {period && data.all ? <button type="button" className="ghost-button is-danger" disabled={saving} onClick={() => withReason((text) => onVoid(period.id, text))}>إلغاء الحركة</button> : null}
          <button type="button" className="ghost-button" onClick={onCancel}>رجوع</button>
        </div>
      </form>
    </Dialog>
  );
}
