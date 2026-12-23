import { ChevronLeft, ChevronRight, PencilLine } from "lucide-react";
import { useCallback, useEffect, useMemo, useState } from "react";
import { createAttendanceClient, type AttendancePeriod, type AttendanceRequest, type CorrectionInput, type MyAttendance } from "../api/attendance";
import {
  clock, dayIn, daysText, disciplineLines, duration, hoursText, isCorrected, isOn, KIND_TEXT, monthRange, monthTitle, rangeText, requestedText, stampIn, startPending, STATUS_TEXT, weekday, type DayRange,
} from "../attendance/attendanceRules";
import { shortDate } from "../dateFormat";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { AttendanceTable, type AttendanceColumn } from "./AttendanceTable";
import { ForgotDialog } from "./AttendanceDialogs";
import { DateInput } from "./DateInput";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./employeeCashErrors.css";
import "./attendance.css";

export const PERIOD_TEXT = { Completed: "مكتمل", Working: "على رأس العمل", Incomplete: "غير مكتمل", Estimated: "تقديري", Unapproved: "بانتظار الموافقة" } as const;

export function PeriodBadge({ period }: { period: AttendancePeriod }) {
  return (
    <>
      <span className="attendance-badge" data-state={period.state}>{PERIOD_TEXT[period.state]}</span>
      {period.state === "Working" && startPending(period) ? <small className="cash-errors-sub">الحضور بانتظار الموافقة</small> : null}
      {isCorrected(period) ? <small className="cash-errors-sub">مصحّح</small> : null}
    </>
  );
}

/** «سجل دوامي»: ملخص الشهر وحركاته وطلبات الموظف نفسه. */
export function AttendanceLogScreen({ session, user, onBack }: { session: DeviceSession; user: CurrentUser; onBack: () => void }) {
  const client = useMemo(() => createAttendanceClient(session), [session]);
  // null: شهر الخادم الحالي (لا يُعتمد على تاريخ الجهاز).
  const [range, setRange] = useState<DayRange | null>(null);
  const [mine, setMine] = useState<MyAttendance | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [fixing, setFixing] = useState<AttendancePeriod | null>(null);
  const [retrying, setRetrying] = useState<AttendanceRequest | null>(null);
  const [stamp, setStamp] = useState(0);

  useEffect(() => {
    let active = true;
    setLoading(true);
    setError("");
    client.mine(range?.from, range?.to).then(
      (next) => {
        if (!active) return;
        setMine(next);
        // ردود الطلبات ظهرت الآن: لا تبقى شارتها على البطاقة.
        if (next.unseen > 0) void client.seen().catch(() => undefined);
      },
      (failure) => { if (active) setError(failure instanceof Error ? failure.message : "تعذر تحميل السجل."); },
    ).finally(() => { if (active) setLoading(false); });
    return () => { active = false; };
  }, [client, range, stamp]);
  const reload = useCallback(() => setStamp((value) => value + 1), []);

  async function submit(input: CorrectionInput) {
    const next = await client.request(input);
    setFixing(null);
    setRetrying(null);
    setInfo(isOn(next.settings, "requireApproval") ? "أُرسل طلبك إلى المسؤول." : "حُفظ التصحيح.");
    reload();
  }

  async function cancel(request: AttendanceRequest) {
    setError("");
    try {
      const open = mine?.current?.id === request.attendanceId && !!mine?.current && startPending(mine.current);
      await client.cancelRequest(request.id);
      setInfo(open ? "أُلغي الطلب وحضوره. سجّل حضورك من جديد." : "أُلغي الطلب.");
      reload();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر إلغاء الطلب.");
    }
  }

  const shown: DayRange | null = range ?? (mine ? { from: mine.from, to: mine.to } : null);
  const today = mine?.today ?? "";
  const month = shown ? monthRange(shown.from) : null;
  const wholeMonth = !!month && !!shown && month.from === shown.from && month.to === shown.to;
  const canFix = !!mine && isOn(mine.settings, "fixRequests");
  const pending = mine?.requests.filter((request) => request.status === "Pending").length ?? 0;
  const zone = mine?.timeZone ?? "Asia/Hebron";
  const result = mine ? disciplineLines(mine.days, today)[0] : undefined;
  const uses = (key: string) => !!mine && isOn(mine.settings, key);
  const nextDay = (period: AttendancePeriod) => !!period.outAt && dayIn(period.outAt, zone) !== period.workDate;

  const columns: AttendanceColumn<AttendancePeriod>[] = [
    { title: "التاريخ", text: (row) => shortDate(row.workDate), sort: (row) => row.inAt, render: (row) => <>{shortDate(row.workDate)}<small className="cash-errors-sub">{weekday(row.workDate)}</small></> },
    { title: "الحضور", text: (row) => clock(row.inAt, zone) },
    { title: "الانصراف", text: (row) => clock(row.outAt, zone), render: (row) => <>{clock(row.outAt, zone)}{nextDay(row) ? <small className="cash-errors-sub">اليوم التالي</small> : null}</> },
    { title: "المدة", text: (row) => duration(row.minutes), sort: (row) => row.minutes, render: (row) => <>{duration(row.minutes)}{row.breakMinutes ? <small className="cash-errors-sub">استراحة {duration(row.breakMinutes)}</small> : null}</> },
    { title: "الحالة", text: (row) => PERIOD_TEXT[row.state], render: (row) => <PeriodBadge period={row} /> },
  ];

  return (
    <section className="new-customer sales-review cash-errors attendance-screen" dir="rtl" aria-label="سجل دوامي">
      <ScreenHeader title="سجل دوامي" context={`${user.displayName} · ${user.branchName}`} onBack={onBack} />
      <div className="cash-errors-body">
        {shown && today ? (
          <FloatingFilters
            className="cash-errors-filters"
            active={!wholeMonth}
            summary={rangeText(shown, today)}
            resetKey={`${shown.from}${shown.to}`}
            main={(
              <div className="attendance-month">
                <button type="button" aria-label="الشهر السابق" onClick={() => setRange(monthRange(shown.from, -1))}><ChevronRight aria-hidden="true" /></button>
                <strong>{wholeMonth ? monthTitle(shown.from) : `${shortDate(shown.from)} – ${shortDate(shown.to)}`}</strong>
                <button type="button" aria-label="الشهر التالي" disabled={monthRange(shown.from, 1).from > today} onClick={() => setRange(monthRange(shown.from, 1))}><ChevronLeft aria-hidden="true" /></button>
              </div>
            )}
          >
            <label>من تاريخ<DateInput value={shown.from} onChange={(event) => event.target.value && setRange({ from: event.target.value, to: shown.to < event.target.value ? event.target.value : shown.to })} /></label>
            <label>إلى تاريخ<DateInput value={shown.to} onChange={(event) => event.target.value && setRange({ from: shown.from > event.target.value ? event.target.value : shown.from, to: event.target.value })} /></label>
            {wholeMonth && month?.from === monthRange(today).from ? null : <button type="button" className="ghost-button" onClick={() => setRange(null)}>هذا الشهر</button>}
          </FloatingFilters>
        ) : null}
        {error ? <p className="form-error" role="alert">{error} {mine ? null : <button type="button" className="cash-errors-link" onClick={reload}>إعادة المحاولة</button>}</p> : null}
        {info ? <p className="update-result is-ok" role="status">{info}</p> : null}
        {!mine && loading ? <Waiting label="جاري تحميل السجل…" /> : null}
        {mine ? (
          <>
            <div className="cash-errors-cards attendance-cards">
              <article><span>أيام العمل</span><strong>{daysText(mine.summary.workDays)}</strong></article>
              <article className="is-net">
                <span>ساعات العمل المكتملة</span><strong>{mine.summary.completedMinutes ? hoursText(mine.summary.completedMinutes) : "—"}</strong>
                {mine.summary.runningMinutes ? <small>وجارٍ الآن {duration(mine.summary.runningMinutes)}</small> : null}
              </article>
              <article><span>متوسط ساعات العمل</span><strong>{hoursText(mine.summary.averageMinutes)}</strong></article>
              <article className={mine.summary.incomplete ? "is-warning" : undefined}><span>سجلات غير مكتملة</span><strong>{mine.summary.incomplete}</strong></article>
              <article className={pending ? "is-warning" : undefined}><span>طلبات بانتظار الموافقة</span><strong>{pending}</strong></article>
              {uses("late") ? <article><span>التأخير</span><strong>{result?.late ? duration(result.late) : "لا يوجد"}</strong>{result?.lateCount ? <small>عدد المرات {result.lateCount}</small> : null}</article> : null}
              {uses("earlyLeave") ? <article><span>الانصراف المبكر</span><strong>{result?.early ? duration(result.early) : "لا يوجد"}</strong></article> : null}
              {uses("overtime") ? <article><span>الساعات الإضافية</span><strong>{result?.overtime ? duration(result.overtime) : "لا يوجد"}</strong></article> : null}
              {uses("shortage") ? <article><span>نقص الساعات</span><strong>{result?.shortage ? duration(result.shortage) : "لا يوجد"}</strong></article> : null}
              {uses("absence") ? <article><span>أيام الغياب</span><strong>{daysText(result?.absent ?? 0)}</strong></article> : null}
            </div>
            <div className="attendance-results">
              <AttendanceTable
                dense
                columns={columns}
                rows={[...mine.periods].sort((a, b) => b.inAt.localeCompare(a.inAt))}
                rowKey={(row) => row.id}
                empty="لا يوجد دوام مسجل في هذه الفترة."
                actions={canFix ? (row) => <button type="button" className="cash-errors-row-action" aria-label={`طلب تصحيح ${shortDate(row.workDate)}`} onClick={() => { setInfo(""); setFixing(row); }}><PencilLine aria-hidden="true" /><span>تصحيح</span></button> : undefined}
              />
            </div>
            {mine.requests.length ? <h3 className="cash-errors-section">طلباتي</h3> : null}
            {mine.requests.length ? (
              <ul className="attendance-requests">
                {mine.requests.map((request) => (
                  <li key={request.id} data-status={request.status}>
                    <div>
                      <strong>{KIND_TEXT[request.kind]}</strong>
                      <span>{weekday(request.workDate)} {shortDate(request.workDate)} · {requestedText(request, zone)}</span>
                      {request.decisionNote && request.status !== "Pending" ? <span>{request.status === "Rejected" ? "سبب الرفض: " : ""}{request.decisionNote}</span> : null}
                      <small>أُرسل {stampIn(request.createdAt, zone)}{request.decidedByName ? ` · ${request.decidedByName}` : request.firstApprovedByName ? ` · وافق ${request.firstApprovedByName} وينتظر المدير` : ""}</small>
                    </div>
                    <span className="attendance-badge" data-state={request.status}>{STATUS_TEXT[request.status]}</span>
                    {request.status === "Pending" && isOn(mine.settings, "cancelRequests") ? <button type="button" className="cash-errors-row-action" onClick={() => void cancel(request)}>إلغاء الطلب</button> : null}
                    {(request.status === "Rejected" || request.status === "Cancelled") && isOn(mine.settings, request.kind === "Fix" ? "fixRequests" : "forgotRequests") ? <button type="button" className="cash-errors-row-action" onClick={() => { setInfo(""); setRetrying(request); }}>إعادة التقديم</button> : null}
                  </li>
                ))}
              </ul>
            ) : null}
            {loading ? <Waiting variant="overlay" label="جاري التحديث…" /> : null}
          </>
        ) : null}
      </div>
      {fixing && mine ? <ForgotDialog mine={mine} initialKind="Fix" period={fixing} onCancel={() => setFixing(null)} onSubmit={submit} /> : null}
      {retrying && mine ? <ForgotDialog mine={mine} retry={retrying} onCancel={() => setRetrying(null)} onSubmit={submit} /> : null}
    </section>
  );
}
