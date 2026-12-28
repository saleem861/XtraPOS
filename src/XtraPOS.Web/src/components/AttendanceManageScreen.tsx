import { FileSpreadsheet, KeyRound, Plus, QrCode, Printer, RefreshCw } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import {
  createAttendanceClient, type AttendanceCheck, type AttendanceComparison, type AttendanceDay, type AttendanceLogEntry, type AttendancePeriod, type AttendanceRequest, type DecisionInput, type ManagedAttendance, type ManualInput, type PeriodState,
} from "../api/attendance";
import {
  attendanceIssues, clock, DAILY_TEXT, dailyRows, daysText, disciplineLines, duration, gapText, hoursText, isCorrected, isOn, KIND_TEXT, monthRange, presetRanges, rangeText, requestedText, signed, SOURCE_TEXT, sourceText, spanText, stampIn, startPending, summarize,
  weekday, type AttendanceIssue, type DailyRow, type DailyState, type DayRange, type DisciplineLine,
} from "../attendance/attendanceRules";
import type { PrintReport } from "../attendance/attendancePrint";
import { shortDate } from "../dateFormat";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { alertsOn, AttendanceAlertList, AttendanceCheckDialog, BranchCodeDialog, checkColumn, useAttendanceAlerts } from "./AttendanceChecks";
import { AttendanceConfirmDialog, PeriodDialog, ReviewDialog } from "./AttendanceDialogs";
import { PERIOD_TEXT, PeriodBadge } from "./AttendanceLogScreen";
import { AttendanceSettingsScreen } from "./AttendanceSettingsScreen";
import { AttendanceTable, downloadReport, printReport, reportOf, type AttendanceColumn } from "./AttendanceTable";
import { DateInput } from "./DateInput";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./employeeCashErrors.css";
import "./attendance.css";
import { inBackground } from "./waitingActivity";

type Tab = "daily" | "requests" | "incomplete" | "reports";
type Report = "summary" | "statement" | "discipline" | "compare" | "sales" | "issues" | "log";
const REPORTS: Record<Report, string> = { summary: "ملخص الدوام", statement: "كشف دوام موظف", discipline: "الانضباط", compare: "الساعات المطلوبة والفعلية", sales: "الدوام وعمليات البيع", issues: "الاستثناءات والمشكلات", log: "سجل التعديلات" };

interface Filters { branchId: string; employeeId: string; state: string; search: string }
const NO_FILTERS: Filters = { branchId: "", employeeId: "", state: "", search: "" };

const REFRESH_MS = 60000;
const sameRange = (data: ManagedAttendance | null, range: DayRange | null) => !!data && (range ? data.from === range.from && data.to === range.to : data.from === data.today && data.to === data.today);

/** «إدارة الدوام»: من حضر، من على رأس العمل، من انصرف، من لم يسجل، وما يحتاج مراجعتي. */
export function AttendanceManageScreen({ session, user, onBack }: { session: DeviceSession; user: CurrentUser; onBack: () => void }) {
  const client = useMemo(() => createAttendanceClient(session), [session]);
  const [chosenTab, setTab] = useState<Tab>("daily");
  const [showSettings, setShowSettings] = useState(false);
  // null: يوم الخادم الحالي.
  const [day, setDay] = useState<string | null>(null);
  const [month, setMonth] = useState<DayRange | null>(null);
  const [today, setToday] = useState("");
  const [report, setReport] = useState<Report>("summary");
  const [filters, setFilters] = useState<Filters>(NO_FILTERS);
  const [data, setData] = useState<ManagedAttendance | null>(null);
  const [log, setLog] = useState<AttendanceLogEntry[] | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [review, setReview] = useState<{ request: AttendanceRequest; mode: "view" | "reject" } | null>(null);
  const [editing, setEditing] = useState<AttendancePeriod | "new" | null>(null);
  const [checks, setChecks] = useState<AttendanceCheck[] | null>(null);
  const [branchCode, setBranchCode] = useState(false);
  const [resettingPin, setResettingPin] = useState("");
  const latest = useRef(0);
  // المسؤول البديل: الطلبات وحدها.
  const onlyRequests = data?.onlyRequests === true;
  const tab: Tab = onlyRequests ? "requests" : chosenTab;
  const alerts = useAttendanceAlerts(client, tab === "daily" && !onlyRequests && alertsOn(data?.settings), data?.now);

  const range = useMemo<DayRange | null>(() => (tab === "reports" ? month ?? (today ? monthRange(today) : null) : day ? { from: day, to: day } : null), [tab, month, today, day]);
  const needsLog = tab === "reports" && (report === "log" || report === "issues");

  const load = useCallback(async () => {
    const id = latest.current + 1;
    latest.current = id;
    setLoading(true);
    try {
      const [next, entries] = await Promise.all([
        client.manage(range?.from ?? "", range?.to ?? ""),
        needsLog && range ? client.log(range.from, range.to) : null,
      ]);
      if (latest.current !== id) return;
      setData(next);
      setToday(next.today);
      setLog(entries?.rows ?? null);
      setError("");
    } catch (failure) {
      if (latest.current === id) setError(failure instanceof Error ? failure.message : "تعذر تحميل الدوام.");
    } finally {
      if (latest.current === id) setLoading(false);
    }
  }, [client, range, needsLog]);

  useEffect(() => { void load(); }, [load]);
  // «الحضور اليومي» يتحدث وحده ما دامت الشاشة ظاهرة.
  useEffect(() => {
    if (tab === "reports" || showSettings) return;
    const timer = window.setInterval(() => { if (document.visibilityState === "visible") inBackground(() => void load()); }, REFRESH_MS);
    return () => window.clearInterval(timer);
  }, [tab, showSettings, load]);

  if (showSettings) return <AttendanceSettingsScreen session={session} onBack={() => { setShowSettings(false); void load(); }} />;

  const ready = sameRange(data, range) && (!needsLog || log !== null);
  const zone = data?.timeZone ?? "Asia/Hebron";
  const change = (patch: Partial<Filters>) => { setInfo(""); setFilters((current) => ({ ...current, ...patch })); };
  const open = (next: Tab) => { setInfo(""); setFilters((current) => ({ ...NO_FILTERS, branchId: current.branchId })); setTab(next); };
  const openStatement = (employeeId: string) => { setInfo(""); setReport("statement"); setFilters((current) => ({ ...NO_FILTERS, branchId: current.branchId, employeeId })); setTab("reports"); };

  const search = filters.search.trim();
  const matches = (row: { employeeId: string; branchId: string | null }, name: string) =>
    (!filters.branchId || row.branchId === filters.branchId) && (!filters.employeeId || row.employeeId === filters.employeeId) && (!search || name.includes(search));

  async function decide(request: AttendanceRequest, input: DecisionInput) {
    const { message } = await client.decide(request.id, input);
    setReview(null);
    setInfo(message);
    await load();
  }

  async function approve(request: AttendanceRequest) {
    setError("");
    try {
      await decide(request, { action: "approve" });
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذرت الموافقة.");
    }
  }

  async function saved(action: Promise<{ message: string }>) {
    const { message } = await action;
    setEditing(null);
    setInfo(message);
    await load();
  }

  const canEdit = (period: AttendancePeriod) => !!data?.canManual && period.employeeId !== data.selfId;
  const editButton = (period: AttendancePeriod, label = "تعديل") => (canEdit(period) ? <button type="button" className="cash-errors-row-action" onClick={() => { setInfo(""); setEditing(period); }}>{label}</button> : "—");

  const daily = data && ready && tab === "daily" ? dailyRows(data).filter((row) => matches(row, row.name)) : [];
  const pending = data?.requests.filter((request) => request.status === "Pending" && matches(request, request.employeeName)) ?? [];
  const incomplete = data?.incomplete.filter((period) => matches(period, period.employeeName)) ?? [];
  // الشارات للفرع المختار كله، لا لبحث أو موظف.
  const inBranch = (row: { branchId: string }) => !filters.branchId || row.branchId === filters.branchId;
  const counts = {
    requests: data?.requests.filter((request) => request.status === "Pending" && inBranch(request)).length ?? 0,
    incomplete: data?.incomplete.filter(inBranch).length ?? 0,
  };

  const branchFilter = data && data.branches.length > 1 ? (
    <label>الفرع
      <select value={filters.branchId} onChange={(event) => change({ branchId: event.target.value })}>
        <option value="">كل الفروع</option>
        {data.branches.map((branch) => <option key={branch.id} value={branch.id}>{branch.name}</option>)}
      </select>
    </label>
  ) : null;
  const searchFilter = <label>بحث بالاسم<input value={filters.search} onChange={(event) => change({ search: event.target.value })} /></label>;
  // تقارير الانضباط تظهر عند احتساب شيء منها في الفترة، ويبقى المفتوح منها.
  const hasReport = (key: Report) => report === key || (key === "discipline" ? !!data?.uses.length : key === "sales" ? !!data?.comparisons?.length : key === "compare" ? !!data?.days.some((entry) => entry.required !== null) : true);
  const branchTitle = data?.branches.find((branch) => branch.id === filters.branchId)?.name ?? (data?.all ? "كل الفروع" : "فروعي");

  return (
    <section className="new-customer sales-review cash-errors attendance-screen" dir="rtl" aria-label="إدارة الدوام">
      <ScreenHeader title="إدارة الدوام" context={user.branchName} onBack={onBack} />
      <div className="cash-errors-body">
        {onlyRequests ? null : <nav className="cash-errors-tabs attendance-tabs" aria-label="أقسام إدارة الدوام">
          <TabButton current={tab} value="daily" onOpen={open}>الحضور اليومي</TabButton>
          <TabButton current={tab} value="requests" count={counts.requests} onOpen={open}>طلبات التصحيح</TabButton>
          <TabButton current={tab} value="incomplete" count={counts.incomplete} onOpen={open}>غير المكتملة</TabButton>
          <TabButton current={tab} value="reports" onOpen={open}>التقارير</TabButton>
          <button type="button" onClick={() => setShowSettings(true)}>الإعدادات</button>
        </nav>}

        {tab === "reports" && range && today ? (
          <FloatingFilters
            className="cash-errors-filters"
            active={!!month || !!filters.branchId || !!filters.employeeId || !!filters.state || !!search}
            summary={[rangeText(range, today), branchTitle].join(" · ")}
            resetKey={JSON.stringify([report, range, filters])}
            main={<>
              <label>التقرير
                <select value={report} onChange={(event) => { setReport(event.target.value as Report); change({ state: "" }); }}>
                  {(Object.keys(REPORTS) as Report[]).filter(hasReport).map((key) => <option key={key} value={key}>{REPORTS[key]}</option>)}
                </select>
              </label>
              <label>الموظف
                <select value={filters.employeeId} onChange={(event) => change({ employeeId: event.target.value })}>
                  <option value="">{report === "statement" ? "اختر الموظف" : "كل الموظفين"}</option>
                  {data?.employees.map((employee) => <option key={employee.id} value={employee.id}>{employee.name}</option>)}
                </select>
              </label>
            </>}
            lead={<>
              <label>من تاريخ<DateInput value={range.from} onChange={(event) => event.target.value && setMonth({ from: event.target.value, to: range.to < event.target.value ? event.target.value : range.to })} /></label>
              <label>إلى تاريخ<DateInput value={range.to} onChange={(event) => event.target.value && setMonth({ from: range.from > event.target.value ? event.target.value : range.from, to: event.target.value })} /></label>
              <div className="cash-errors-presets floating-wide">
                {presetRanges(today).map((preset) => <button key={preset.label} type="button" aria-pressed={preset.range.from === range.from && preset.range.to === range.to} onClick={() => setMonth(preset.range)}>{preset.label}</button>)}
              </div>
            </>}
          >
            {branchFilter}
            {report === "statement" ? (
              <label>الحالة
                <select value={filters.state} onChange={(event) => change({ state: event.target.value })}>
                  <option value="">الكل</option>
                  {(Object.keys(PERIOD_TEXT) as PeriodState[]).map((state) => <option key={state} value={state}>{PERIOD_TEXT[state]}</option>)}
                </select>
              </label>
            ) : searchFilter}
          </FloatingFilters>
        ) : null}
        {tab !== "reports" && data ? (
          <FloatingFilters
            className="cash-errors-filters"
            active={!!filters.branchId || !!search || !!day}
            summary={[tab === "daily" && data.from !== data.today ? shortDate(data.from) : "", branchTitle].filter(Boolean).join(" · ")}
            resetKey={JSON.stringify([tab, filters, day])}
            main={branchFilter ?? searchFilter}
          >
            {branchFilter ? searchFilter : null}
            {tab === "daily" ? <label>اليوم<DateInput value={day ?? data.today} max={data.today} onChange={(event) => setDay(event.target.value && event.target.value !== data.today ? event.target.value : null)} /></label> : null}
            <div className="cash-errors-tools floating-wide">
              <button type="button" onClick={() => void load()}><RefreshCw aria-hidden="true" />تحديث</button>
              {data.canManual ? <button type="button" onClick={() => setEditing("new")}><Plus aria-hidden="true" />حركة يدوية</button> : null}
              {isOn(data.settings, "qr") && !onlyRequests ? <button type="button" onClick={() => setBranchCode(true)}><QrCode aria-hidden="true" />رمز الفرع</button> : null}
            </div>
          </FloatingFilters>
        ) : null}

        {error ? <p className="form-error" role="alert">{error} {data ? null : <button type="button" className="cash-errors-link" onClick={() => void load()}>إعادة المحاولة</button>}</p> : null}
        {info ? <p className="update-result is-ok" role="status">{info}</p> : null}
        {!ready && !error ? <Waiting label="جاري تحميل الدوام…" /> : null}

        {tab === "daily" && data?.from === data?.today ? <AttendanceAlertList alerts={alerts} /> : null}
        {data && ready && tab === "daily" ? (
          <Daily checks={data.checks ?? []} onChecks={setChecks} rows={daily} requests={counts.requests} incomplete={counts.incomplete} state={filters.state as DailyState | ""} zone={zone} manyBranches={data.branches.length > 1} uses={data.uses}
            onState={(state) => change({ state: filters.state === state ? "" : state })} onOpen={open} onEmployee={openStatement} />
        ) : null}
        {data && ready && tab === "requests" ? (
          <div className="attendance-results">
            <AttendanceTable
              columns={requestColumns(zone, pending)}
              rows={pending}
              rowKey={(row) => row.id}
              empty="لا توجد طلبات بانتظار الموافقة."
              onRow={(request) => { setInfo(""); setReview({ request, mode: "view" }); }}
              actions={(request) => (request.employeeId === data.selfId ? <small>طلبك يعتمده مسؤول آخر</small> : request.firstApprovedByName && !data.all ? <small>ينتظر موافقة المدير</small> : <>
                <button type="button" className="cash-errors-row-action is-ok" disabled={loading} onClick={() => void approve(request)}>قبول</button>
                <button type="button" className="cash-errors-row-action is-danger" onClick={() => { setInfo(""); setReview({ request, mode: "reject" }); }}>رفض</button>
              </>)}
            />
          </div>
        ) : null}
        {data && ready && tab === "incomplete" ? (
          <div className="attendance-results">
            {incomplete.length ? <p className="attendance-hint">{data.canManual ? "لا تُحسب ساعاتها حتى يُدخل وقت الانصراف الحقيقي." : "لا تُحسب ساعاتها حتى يرسل الموظف طلب تصحيح أو يكملها المدير."}</p> : null}
            <AttendanceTable
              columns={[
                { title: "الموظف", text: (row: AttendancePeriod) => row.employeeName },
                { title: "الفرع", text: (row) => row.branchName },
                { title: "اليوم", text: (row) => `${weekday(row.workDate)} ${shortDate(row.workDate)}`, sort: (row) => row.inAt },
                { title: "الحضور", text: (row) => clock(row.inAt, zone) },
                ...(incomplete.some((row) => row.outAt) ? [{ title: "الانصراف التقديري", text: (row: AttendancePeriod) => clock(row.outAt, zone) }] : []),
              ]}
              rows={incomplete}
              rowKey={(row) => row.id}
              empty="لا توجد سجلات غير مكتملة."
              actions={data.canManual ? (row) => editButton(row, row.outAt ? "مراجعة الوقت" : "إدخال الانصراف") : undefined}
            />
          </div>
        ) : null}
        {data && ready && tab === "reports" && range ? (
          <ReportView
            key={report}
            report={report}
            data={data}
            log={log ?? []}
            filters={filters}
            matches={matches}
            meta={[`الفترة: ${shortDate(range.from)}/${range.from.slice(0, 4)} – ${shortDate(range.to)}/${range.to.slice(0, 4)}`, `الفرع: ${branchTitle}`]}
            onEmployee={openStatement}
            onChecks={setChecks}
            onResetPin={setResettingPin}
            onExport={async (sheet) => {
              setError("");
              try { await downloadReport(client, sheet); } catch (failure) { setError(failure instanceof Error ? failure.message : "تعذر التصدير."); }
            }}
            editButton={editButton}
            onIssue={(issue) => {
              setInfo("");
              if (issue.request) setReview({ request: issue.request, mode: "view" });
              else if (issue.showLog) { setReport("log"); setFilters((current) => ({ ...current, employeeId: issue.employeeId, state: "", search: "" })); }
              else if (issue.period) setEditing(issue.period);
            }}
          />
        ) : null}
      </div>

      {review && data ? <ReviewDialog key={review.request.id} request={review.request} data={data} client={client} initialMode={review.mode} onCancel={() => setReview(null)} onDecide={(input) => decide(review.request, input)} /> : null}
      {checks ? <AttendanceCheckDialog checks={checks} zone={zone} client={client} onClose={() => setChecks(null)} /> : null}
      {resettingPin ? (
        <AttendanceConfirmDialog title="حذف رمز الدوام؟ يختار الموظف رمزاً جديداً عند أول تسجيل." onCancel={() => setResettingPin("")} onConfirm={() => {
          setResettingPin("");
          saved(client.resetPin(resettingPin)).catch((failure) => setError(failure instanceof Error ? failure.message : "تعذر حذف الرمز."));
        }} />
      ) : null}
      {branchCode && data ? <BranchCodeDialog client={client} branches={data.branches} initialBranch={filters.branchId || session.branchId} onClose={() => setBranchCode(false)} /> : null}
      {editing && data ? (
        <PeriodDialog
          period={editing === "new" ? undefined : editing}
          data={data}
          onCancel={() => setEditing(null)}
          onSave={(input: ManualInput) => saved(client.savePeriod(input))}
          onVoid={(id, reason) => saved(client.voidPeriod(id, reason))}
        />
      ) : null}
    </section>
  );
}

function TabButton({ current, value, count = 0, onOpen, children }: { current: Tab; value: Tab; count?: number; onOpen: (tab: Tab) => void; children: string }) {
  return (
    <button type="button" className={current === value ? "is-selected" : undefined} aria-pressed={current === value} onClick={() => onOpen(value)}>
      {children}{count ? <b>{count}</b> : null}
    </button>
  );
}

function requestColumns(zone: string, rows: AttendanceRequest[]): AttendanceColumn<AttendanceRequest>[] {
  return [
    { title: "الموظف", text: (row) => row.employeeName },
    { title: "الفرع", text: (row) => row.branchName },
    { title: "اليوم", text: (row) => `${weekday(row.workDate)} ${shortDate(row.workDate)}`, sort: (row) => row.workDate },
    { title: "نوع الطلب", text: (row) => KIND_TEXT[row.kind] },
    { title: "الوقت المطلوب", text: (row) => requestedText(row, zone), render: (row) => <strong>{requestedText(row, zone)}</strong> },
    ...(rows.some((row) => row.firstApprovedByName) ? [{ title: "الموافقة الأولى", text: (row: AttendanceRequest) => row.firstApprovedByName ?? "—" }] : []),
  ];
}

function Daily({ rows, requests, incomplete, state, zone, manyBranches, uses, checks, onState, onOpen, onEmployee, onChecks }: {
  rows: DailyRow[];
  requests: number;
  incomplete: number;
  state: DailyState | "";
  zone: string;
  manyBranches: boolean;
  uses: string[];
  checks: AttendanceCheck[];
  onChecks: (checks: AttendanceCheck[]) => void;
  onState: (state: DailyState | "") => void;
  onOpen: (tab: Tab) => void;
  onEmployee: (id: string) => void;
}) {
  const count = (value: DailyState) => rows.filter((row) => row.state === value).length;
  const columns: AttendanceColumn<DailyRow>[] = [
    { title: "الموظف", text: (row) => row.name },
    ...(manyBranches ? [{ title: "الفرع", text: (row: DailyRow) => row.branch }] : []),
    { title: "الحضور", text: (row) => clock(row.inAt, zone), sort: (row) => row.inAt },
    { title: "الانصراف", text: (row) => clock(row.outAt, zone), sort: (row) => row.outAt },
    { title: "المدة", text: (row) => duration(row.minutes), sort: (row) => row.minutes },
    ...(uses.includes("late") ? [{ title: "التأخير", text: (row: DailyRow) => (row.late ? duration(row.late) : "—"), sort: (row: DailyRow) => row.late }] : []),
    ...(checks.length ? [checkColumn((row: DailyRow) => checks.filter((check) => row.periods.some((period) => period.id === check.attendanceId)), onChecks)] : []),
    { title: "الحالة", text: (row) => DAILY_TEXT[row.state], render: (row) => <><span className="attendance-badge" data-state={row.state}>{DAILY_TEXT[row.state]}</span>{row.periods.some(startPending) ? <small className="cash-errors-sub">الحضور بانتظار الموافقة</small> : null}</> },
  ];
  const indicator = (value: DailyState | "", label: string, amount: number) => (
    <button type="button" data-state={value || "all"} aria-pressed={state === value} onClick={() => onState(value)}><span>{label}</span><strong>{amount}</strong></button>
  );
  return (
    <>
      <div className="attendance-indicators">
        {indicator("", "الموظفون النشطون", rows.length)}
        {indicator("working", "على رأس العمل", count("working"))}
        {indicator("done", "أنهوا الدوام", count("done"))}
        {uses.includes("absence") && count("absent") ? indicator("absent", "غائبون", count("absent")) : null}
        {indicator("none", "لم يسجلوا حضورهم", count("none"))}
        <button type="button" data-state="Pending" onClick={() => onOpen("requests")}><span>طلبات تحتاج مراجعة</span><strong>{requests}</strong></button>
        <button type="button" data-state="incomplete" onClick={() => onOpen("incomplete")}><span>سجلات غير مكتملة</span><strong>{incomplete}</strong></button>
      </div>
      <div className="attendance-results">
        <AttendanceTable columns={columns} rows={state ? rows.filter((row) => row.state === state) : rows} rowKey={(row) => row.employeeId} empty="لا يوجد موظفون في هذه القائمة." onRow={(row) => onEmployee(row.employeeId)} />
      </div>
    </>
  );
}

interface SummaryLine extends ReturnType<typeof summarize> { employeeId: string; name: string }

function ReportView({ report, data, log, filters, matches, meta, onEmployee, onChecks, onResetPin, onExport, onIssue, editButton }: {
  report: Report;
  data: ManagedAttendance;
  log: AttendanceLogEntry[];
  filters: Filters;
  matches: (row: { employeeId: string; branchId: string | null }, name: string) => boolean;
  meta: string[];
  onEmployee: (id: string) => void;
  onChecks: (checks: AttendanceCheck[]) => void;
  onResetPin: (employeeId: string) => void;
  onExport: (sheet: PrintReport) => Promise<void>;
  onIssue: (issue: AttendanceIssue) => void;
  editButton: (period: AttendancePeriod) => ReactNode;
}) {
  const zone = data.timeZone;
  const periods = data.periods.filter((period) => matches(period, period.employeeName));
  const requests = data.requests.filter((request) => request.workDate >= data.from && request.workDate <= data.to && matches(request, request.employeeName));
  const stamp = `أُنشئ ${stampIn(data.now, zone)}`;
  const tools = (sheet: PrintReport) => (
    <div className="cash-errors-tools attendance-tools">
      <button type="button" onClick={() => printReport({ ...sheet, meta: [...sheet.meta, stamp] })}><Printer aria-hidden="true" />طباعة / PDF</button>
      <button type="button" className="is-excel" onClick={() => void onExport({ ...sheet, meta: [...sheet.meta, stamp] })}><FileSpreadsheet aria-hidden="true" />Excel</button>
    </div>
  );

  if (report === "statement") {
    const employee = data.employees.find((entry) => entry.id === filters.employeeId);
    if (!filters.employeeId) return <p className="cash-errors-empty attendance-empty">اختر الموظف لعرض كشف دوامه.</p>;
    const name = employee?.name ?? periods[0]?.employeeName ?? "";
    const summary = summarize(periods, requests);
    const rows = [...periods].filter((period) => !filters.state || period.state === filters.state).sort((a, b) => a.inAt.localeCompare(b.inAt));
    const checksOf = (period: AttendancePeriod) => (data.checks ?? []).filter((check) => check.attendanceId === period.id);
    const facts: [string, string][] = [
      ["أيام العمل", daysText(summary.workDays)],
      ["إجمالي ساعات العمل", summary.completedMinutes ? hoursText(summary.completedMinutes) : "—"],
      ["متوسط الدوام اليومي", hoursText(summary.averageMinutes)],
      ["مرات نسيان التسجيل", String(summary.forgotten)],
      ["الحركات المصححة", String(summary.corrected)],
      ["السجلات غير المكتملة", String(summary.incomplete)],
      ...(summary.runningMinutes ? [["جارٍ الآن", duration(summary.runningMinutes)] as [string, string]] : []),
    ];
    const columns: AttendanceColumn<AttendancePeriod>[] = [
      { title: "اليوم", text: (row) => `${weekday(row.workDate)} ${shortDate(row.workDate)}`, sort: (row) => row.inAt },
      ...(new Set(rows.map((row) => row.branchId)).size > 1 ? [{ title: "الفرع", text: (row: AttendancePeriod) => row.branchName }] : []),
      { title: "الحضور", text: (row) => clock(row.inAt, zone) },
      { title: "الانصراف", text: (row) => clock(row.outAt, zone) },
      { title: "المدة", text: (row) => duration(row.minutes), sort: (row) => row.minutes },
      ...(rows.some((row) => row.breakMinutes) ? [{ title: "الاستراحة", text: (row: AttendancePeriod) => (row.breakMinutes ? duration(row.breakMinutes) : "—"), sort: (row: AttendancePeriod) => row.breakMinutes ?? 0 }] : []),
      { title: "الحالة", text: (row) => PERIOD_TEXT[row.state], render: (row) => <PeriodBadge period={row} /> },
      ...(rows.some((row) => checksOf(row).length) ? [checkColumn(checksOf, onChecks)] : []),
      ...(rows.some(isCorrected) ? [{ title: "المصدر", text: sourceText }] : []),
    ];
    return (
      <>
        <div className="cash-errors-statement-head"><h2>{name}</h2>{tools(reportOf(`كشف دوام ${name}`, meta, columns, rows, facts))}</div>
        {isOn(data.settings, "pin") ? <div className="cash-errors-tools attendance-tools"><button type="button" onClick={() => onResetPin(filters.employeeId)}><KeyRound aria-hidden="true" />نسي رمز الدوام</button></div> : null}
        <div className="cash-errors-cards attendance-cards">
          {facts.map(([label, value]) => <article key={label}><span>{label}</span><strong>{value}</strong></article>)}
        </div>
        <div className="attendance-results">
          <AttendanceTable columns={columns} rows={rows} rowKey={(row) => row.id} empty="لا يوجد دوام مسجل في هذه الفترة." actions={data.canManual && filters.employeeId !== data.selfId ? editButton : undefined} />
        </div>
      </>
    );
  }

  if (report === "discipline" || report === "compare") {
    const days = data.days.filter((day) => matches(day, day.employeeName));
    const lines = disciplineLines(days, data.today);
    const uses = (key: string) => data.uses.includes(key);
    const total = (pick: (line: DisciplineLine) => number) => lines.reduce((sum, line) => sum + pick(line), 0);
    const amount = (title: string, pick: (line: DisciplineLine) => number, text: (value: number) => string = String): AttendanceColumn<DisciplineLine> =>
      ({ title, text: (line) => (pick(line) ? text(pick(line)) : "—"), sort: pick, total: total(pick) ? text(total(pick)) : "—" });
    if (report === "discipline" && filters.employeeId) {
      const columns: AttendanceColumn<AttendanceDay>[] = [
        { title: "اليوم", text: (row) => `${weekday(row.date)} ${shortDate(row.date)}`, sort: (row) => row.date },
        { title: "المدة", text: (row) => duration(row.actual), sort: (row) => row.actual },
        ...(uses("late") ? [{ title: "التأخير", text: (row: AttendanceDay) => (row.late ? duration(row.late) : "—"), sort: (row: AttendanceDay) => row.late }] : []),
        ...(uses("earlyLeave") ? [{ title: "انصراف مبكر", text: (row: AttendanceDay) => (row.early ? duration(row.early) : "—"), sort: (row: AttendanceDay) => row.early }] : []),
        ...(uses("overtime") ? [{ title: "إضافي", text: (row: AttendanceDay) => (row.overtime ? duration(row.overtime) : "—"), sort: (row: AttendanceDay) => row.overtime }] : []),
        ...(uses("shortage") ? [{ title: "نقص", text: (row: AttendanceDay) => (row.shortage ? duration(row.shortage) : "—"), sort: (row: AttendanceDay) => row.shortage }] : []),
        { title: "النتيجة", text: (row) => (row.absent ? "غائب" : row.open ? "غير نهائية" : row.off ? "يوم عطلة" : "حاضر") },
      ];
      const name = data.employees.find((entry) => entry.id === filters.employeeId)?.name ?? "";
      return (
        <>
          <div className="cash-errors-statement-head"><h2>{name}</h2>{tools(reportOf(`انضباط ${name}`, meta, columns, days))}</div>
          <div className="attendance-results"><AttendanceTable columns={columns} rows={days} rowKey={(row) => row.date} empty="لا توجد أيام محتسبة في هذه الفترة." /></div>
        </>
      );
    }
    const open = lines.some((line) => line.open);
    const columns: AttendanceColumn<DisciplineLine>[] = report === "compare" ? [
      { title: "الموظف", text: (row) => row.name },
      amount("المطلوب", (line) => line.required, duration),
      amount("الفعلي", (line) => line.actual, duration),
      { title: "الفرق", text: (row) => (row.open ? `غير نهائي (${row.open})` : row.actual === row.required ? "مطابق" : signed(row.actual - row.required)), sort: (row) => (row.open ? null : row.actual - row.required), total: open ? "غير نهائي" : signed(total((line) => line.actual - line.required)) },
    ] : [
      { title: "الموظف", text: (row) => row.name },
      ...(uses("absence") ? [amount("أيام الغياب", (line) => line.absent)] : []),
      ...(uses("late") ? [amount("مرات التأخير", (line) => line.lateCount), amount("مدة التأخير", (line) => line.late, duration)] : []),
      ...(uses("earlyLeave") ? [amount("مرات الانصراف المبكر", (line) => line.earlyCount), amount("مدة الانصراف المبكر", (line) => line.early, duration)] : []),
      ...(uses("overtime") ? [amount("ساعات إضافية", (line) => line.overtime, duration)] : []),
      ...(uses("shortage") ? [amount("نقص الساعات", (line) => line.shortage, duration)] : []),
      ...(open ? [amount("أيام غير نهائية", (line) => line.open)] : []),
    ];
    return (
      <>
        {tools(reportOf(REPORTS[report], meta, columns, lines))}
        <p className="attendance-hint">{report === "compare" ? "حتى أمس. " : ""}{open ? "أيام فيها دوام غير مكتمل أو طلب معلق لا نتيجة نهائية لها حتى تُراجع. " : ""}للمراجعة فقط، ولا يُخصم شيء من الراتب.</p>
        <div className="attendance-results"><AttendanceTable columns={columns} rows={lines} rowKey={(row) => row.employeeId} empty="لا توجد أيام محتسبة في هذه الفترة." onRow={(row) => onEmployee(row.employeeId)} /></div>
      </>
    );
  }

  if (report === "sales") {
    const rows = (data.comparisons ?? []).filter((row) => matches(row, row.employeeName));
    const first = rows.some((row) => row.firstSale);
    const last = rows.some((row) => row.lastSale);
    const gap = (minutes: number | null, far: boolean) => (far ? <strong className="attendance-outside">{gapText(minutes)}</strong> : gapText(minutes));
    const columns: AttendanceColumn<AttendanceComparison>[] = [
      { title: "الموظف", text: (row) => row.employeeName },
      { title: "اليوم", text: (row) => `${weekday(row.date)} ${shortDate(row.date)}`, sort: (row) => row.date },
      { title: "الحضور", text: (row) => clock(row.inAt, zone) },
      ...(first ? [
        { title: "أول بيع", text: (row: AttendanceComparison) => clock(row.firstSale, zone) },
        { title: "أول بيع عن الحضور", text: (row: AttendanceComparison) => gapText(row.firstGap), sort: (row: AttendanceComparison) => row.firstGap, render: (row: AttendanceComparison) => gap(row.firstGap, row.firstFar) },
      ] : []),
      ...(last ? [
        { title: "آخر بيع", text: (row: AttendanceComparison) => clock(row.lastSale, zone) },
        { title: "الانصراف", text: (row: AttendanceComparison) => clock(row.outAt, zone) },
        { title: "الانصراف عن آخر بيع", text: (row: AttendanceComparison) => gapText(row.lastGap), sort: (row: AttendanceComparison) => row.lastGap, render: (row: AttendanceComparison) => gap(row.lastGap, row.lastFar) },
      ] : []),
      { title: "عدد المبيعات", text: (row) => String(row.sales), sort: (row) => row.sales },
    ];
    return (
      <>
        {tools(reportOf(REPORTS.sales, meta, columns, rows))}
        <p className="attendance-hint">للسؤال فقط، ولا يغيّر الدوام. من لم يبع في ذلك اليوم لا يظهر هنا.</p>
        <div className="attendance-results"><AttendanceTable columns={columns} rows={rows} rowKey={(row) => `${row.employeeId}${row.date}`} empty="لا توجد أيام للمقارنة في هذه الفترة." /></div>
      </>
    );
  }

  if (report === "issues") {
    const rows = attendanceIssues(data, log).filter((issue) => matches(issue, issue.employeeName));
    const columns: AttendanceColumn<AttendanceIssue>[] = [
      { title: "الموظف", text: (row) => row.employeeName },
      ...(data.branches.length > 1 ? [{ title: "الفرع", text: (row: AttendanceIssue) => row.branchName }] : []),
      { title: "اليوم", text: (row) => shortDate(row.date), sort: (row) => row.date },
      { title: "المشكلة", text: (row) => row.problem, render: (row) => <strong>{row.problem}</strong> },
      { title: "التفاصيل", text: (row) => row.detail },
      { title: "المطلوب", text: (row) => row.action },
    ];
    return (
      <>
        {tools(reportOf(REPORTS.issues, meta, columns, rows))}
        <div className="attendance-results">
          <AttendanceTable
            columns={columns}
            rows={rows}
            rowKey={(row) => row.key}
            empty="لا توجد حالات تحتاج تدخلك."
            actions={(issue) => (issue.request || issue.showLog || (issue.period && data.canManual && issue.employeeId !== data.selfId)
              ? <button type="button" className="cash-errors-row-action" onClick={() => onIssue(issue)}>{issue.showLog ? "عرض السجل" : "معالجة"}</button> : "—")}
          />
        </div>
      </>
    );
  }

  if (report === "log") {
    const rows = log.filter((entry) => matches(entry, entry.employeeName));
    const columns: AttendanceColumn<AttendanceLogEntry>[] = [
      { title: "الموظف", text: (row) => row.employeeName },
      { title: "اليوم", text: (row) => shortDate(row.workDate), sort: (row) => row.workDate },
      { title: "الحركة الأصلية", text: (row) => (row.action === "Create" ? "لا يوجد" : spanText(row.oldIn, row.oldOut, zone)) },
      { title: "الحركة المعدلة", text: (row) => (row.action === "Void" ? "أُلغيت" : spanText(row.newIn, row.newOut, zone)) },
      { title: "المسؤول", text: (row) => row.actorName },
      { title: "السبب", text: (row) => row.reason || "—" },
      { title: "المصدر", text: (row) => SOURCE_TEXT[row.source] ?? row.source },
      { title: "وقت التعديل", text: (row) => stampIn(row.createdAt, zone), sort: (row) => row.createdAt },
    ];
    return (
      <>
        {tools(reportOf(REPORTS.log, meta, columns, rows))}
        <div className="attendance-results"><AttendanceTable columns={columns} rows={rows} rowKey={(row) => String(row.id)} empty="لا توجد تعديلات في هذه الفترة." /></div>
      </>
    );
  }

  const people = new Map<string, string>();
  for (const row of [...periods, ...requests]) people.set(row.employeeId, row.employeeName);
  const rows: SummaryLine[] = [...people].map(([employeeId, name]) => ({
    employeeId,
    name,
    ...summarize(periods.filter((period) => period.employeeId === employeeId), requests.filter((request) => request.employeeId === employeeId)),
  })).sort((a, b) => a.name.localeCompare(b.name, "ar"));
  const all = summarize(periods, requests);
  const averages = rows.filter((row) => row.averageMinutes !== null);
  const columns: AttendanceColumn<SummaryLine>[] = [
    { title: "الموظف", text: (row) => row.name },
    { title: "أيام العمل", text: (row) => String(row.workDays), sort: (row) => row.workDays, total: String(rows.reduce((total, row) => total + row.workDays, 0)) },
    { title: "إجمالي الساعات", text: (row) => duration(row.completedMinutes || null), sort: (row) => row.completedMinutes || null, total: duration(all.completedMinutes || null) },
    { title: "المتوسط اليومي", text: (row) => duration(row.averageMinutes), sort: (row) => row.averageMinutes, total: averages.length ? duration(Math.round(averages.reduce((total, row) => total + row.averageMinutes!, 0) / averages.length)) : "—" },
    { title: "النسيان", text: (row) => String(row.forgotten), sort: (row) => row.forgotten, total: String(all.forgotten) },
    { title: "غير مكتمل", text: (row) => String(row.incomplete), sort: (row) => row.incomplete, total: String(all.incomplete) },
  ];
  return (
    <>
      {tools(reportOf("ملخص الدوام", meta, columns, rows))}
      {all.runningMinutes || all.incomplete ? <p className="attendance-hint">الساعات للدوام المكتمل فقط. الجاري الآن وغير المكتمل لا يدخلان في المجموع.</p> : null}
      <div className="attendance-results"><AttendanceTable columns={columns} rows={rows} rowKey={(row) => row.employeeId} empty="لا يوجد دوام مسجل في هذه الفترة." onRow={(row) => onEmployee(row.employeeId)} /></div>
    </>
  );
}
