import { BadgeCheck, ClipboardPlus, History, PencilLine, RefreshCw, TriangleAlert } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  createStaffAuditClient,
  difference,
  FIELD_NAMES,
  FOLLOW_UP_TEXT,
  scoreText,
  thisMonth,
  VERIFY_METHODS,
  type StaffAuditCheck,
  type StaffAuditCheckInput,
  type StaffAuditChecks,
  type StaffAuditClient,
  type StaffAuditHistoryRow,
  type StaffAuditOverviewRow,
  type StaffAuditRole,
  type StaffAuditScore,
  type StaffAuditSetup,
  type StaffAuditStatus,
} from "../api/staffAudit";
import { formatDateTime } from "../dateFormat";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { StaffTaskRates } from "./DailyTasksReportScreen";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./staffAudit.css";

type Tab = "overview" | "employee";

const STATUS_CLASS: Record<StaffAuditStatus, string> = {
  Pending: "is-pending",
  Matched: "is-ok",
  Inquiry: "is-ask",
  Mismatch: "is-bad",
  NotApplicable: "is-na",
};

function money(value: number) {
  return value.toFixed(2);
}

function num(value: number | null) {
  return value == null ? "—" : String(Number(value.toFixed(4)));
}

function stamp(value: string) {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? value : formatDateTime(date);
}

function todayText() {
  const date = new Date();
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, "0")}-${String(date.getDate()).padStart(2, "0")}`;
}

/**
 * «التدقيق والمراجعة ← التدقيق المالي» (دليل التدقيق المالي وتقييم الموظفين، 19 ديسمبر 2026):
 * تقرير الشهر لكل موظف، وبطاقة الموظف (البنود والأوزان والفحوص) وإدخال فحص وسجله واعتماد العلامة.
 */
export function StaffAuditScreen({ session, user, onBack }: { session: DeviceSession; user: CurrentUser; onBack: () => void }) {
  const client = useMemo(() => createStaffAuditClient(session), [session]);
  const [setup, setSetup] = useState<StaffAuditSetup | null>(null);
  const [error, setError] = useState("");
  const [tab, setTab] = useState<Tab>("overview");
  const [month, setMonth] = useState(thisMonth());
  const [branchId, setBranchId] = useState("");
  const [employeeId, setEmployeeId] = useState("");
  const [role, setRole] = useState("Sales");

  useEffect(() => {
    let alive = true;
    client.setup().then((value) => { if (alive) setSetup(value); }).catch((caught: unknown) => {
      if (alive) setError(caught instanceof Error ? caught.message : "تعذر تحميل تقييم الموظفين.");
    });
    return () => { alive = false; };
  }, [client]);

  function openEmployee(row: StaffAuditOverviewRow) {
    setEmployeeId(row.employeeId);
    setRole(row.role);
    setTab("employee");
  }

  return (
    <section className="staff-audit" dir="rtl" aria-label="التدقيق المالي">
      <ScreenHeader title="التدقيق المالي" context={user.branchName} onBack={onBack} />
      <div className="staff-audit-bar">
        <div className="staff-audit-tabs" role="tablist">
          <button type="button" role="tab" aria-selected={tab === "overview"} className={tab === "overview" ? "is-active" : ""} onClick={() => setTab("overview")}>تقرير الشهر</button>
          <button type="button" role="tab" aria-selected={tab === "employee"} className={tab === "employee" ? "is-active" : ""} onClick={() => setTab("employee")}>بطاقة الموظف</button>
        </div>
        <label>الشهر<input type="month" value={month} onChange={(event) => setMonth(event.target.value || thisMonth())} /></label>
        <label>الفرع
          <select value={branchId} disabled={!setup?.canManageAll} onChange={(event) => setBranchId(event.target.value)}>
            <option value="">{setup?.canManageAll ? "كل الفروع" : "فرعي"}</option>
            {setup?.canManageAll ? setup.branches.map((branch) => <option key={branch.id} value={branch.id}>{branch.name}</option>) : null}
          </select>
        </label>
        {tab === "employee" && setup ? (
          <>
            <label>الموظف
              <select value={employeeId} onChange={(event) => setEmployeeId(event.target.value)}>
                <option value="">اختر الموظف</option>
                {setup.employees.map((row) => <option key={row.id} value={row.id}>{row.number ? `${row.number} — ` : ""}{row.name}{row.isSelf ? " (أنت)" : ""}</option>)}
              </select>
            </label>
            <label>الصفة وقت العملية
              <select value={role} onChange={(event) => setRole(event.target.value)}>
                {setup.roles.map((row) => <option key={row.code} value={row.code}>{row.name}</option>)}
              </select>
            </label>
          </>
        ) : null}
      </div>

      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {!setup && !error ? <Waiting label="جاري التحميل…" /> : null}
      {setup && tab === "overview" ? <Overview client={client} month={month} branchId={branchId} onOpen={openEmployee} /> : null}
      {setup && tab === "employee" ? (
        employeeId
          ? <EmployeeCard client={client} session={session} setup={setup} deviceBranchId={session.branchId ?? ""} employeeId={employeeId} role={role} month={month} branchId={branchId} />
          : <p className="staff-audit-empty">اختر الموظف وصفته وقت العملية لعرض بطاقته وتسجيل الفحوص.</p>
      ) : null}
    </section>
  );
}

function Overview({ client, month, branchId, onOpen }: {
  client: StaffAuditClient;
  month: string;
  branchId: string;
  onOpen: (row: StaffAuditOverviewRow) => void;
}) {
  const [rows, setRows] = useState<StaffAuditOverviewRow[] | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const request = useRef(0);

  const load = useCallback(async () => {
    const id = ++request.current;
    setLoading(true);
    setError("");
    try {
      const data = await client.overview(month, branchId);
      if (request.current === id) setRows(data.rows);
    } catch (caught) {
      if (request.current === id) setError(caught instanceof Error ? caught.message : "تعذر تحميل تقرير الشهر.");
    } finally {
      if (request.current === id) setLoading(false);
    }
  }, [client, month, branchId]);

  useEffect(() => { void load(); }, [load]);

  const totals = useMemo(() => (rows ?? []).reduce(
    (sum, row) => ({ shortage: sum.shortage + row.score.shortage, excess: sum.excess + row.score.excess, severe: sum.severe + row.score.severeCount, open: sum.open + row.openCases }),
    { shortage: 0, excess: 0, severe: 0, open: 0 },
  ), [rows]);

  return (
    <div className="staff-audit-body">
      <div className="staff-audit-cards">
        <article><span>موظفون مقيّمون</span><strong>{rows?.length ?? 0}</strong></article>
        <article className="is-bad"><span>العجز</span><strong>{money(totals.shortage)}</strong></article>
        <article className="is-ok"><span>الزيادة</span><strong>{money(totals.excess)}</strong></article>
        <article><span>حالات مفتوحة</span><strong>{totals.open}</strong><small>{totals.severe} مخالفة جسيمة</small></article>
        <button type="button" className="staff-audit-refresh" onClick={() => void load()}><RefreshCw aria-hidden="true" />تحديث</button>
      </div>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      <div className="staff-audit-table" style={{ position: "relative" }}>
        {loading ? <Waiting variant="overlay" label="جاري التحميل…" /> : null}
        <table>
          <thead>
            <tr><th>الموظف</th><th>الصفة</th><th>العلامة</th><th>الحالة</th><th>التغطية</th><th>العجز</th><th>الزيادة</th><th>مفتوحة</th><th>اعتماد</th></tr>
          </thead>
          <tbody>
            {rows && rows.length === 0 ? <tr><td colSpan={9} className="staff-audit-empty">لا توجد فحوص في هذا الشهر. افتح «بطاقة الموظف» وسجّل أول فحص.</td></tr> : null}
            {(rows ?? []).map((row) => (
              <tr key={`${row.employeeId}|${row.role}`} onClick={() => onOpen(row)}>
                <td data-label="الموظف"><strong>{row.employeeName}</strong></td>
                <td data-label="الصفة">{row.roleName}</td>
                <td data-label="العلامة"><ScoreBadge score={row.score} /></td>
                <td data-label="الحالة">{stateLabel(row.score)}{row.score.severeCount > 0 ? <span className="staff-audit-severe"><TriangleAlert aria-hidden="true" />جسيمة {row.score.severeCount}</span> : null}</td>
                <td data-label="التغطية">{row.score.coverage.toFixed(1)}٪ <small>({row.score.decided} من {row.score.required})</small></td>
                <td data-label="العجز" className="is-bad">{money(row.score.shortage)}</td>
                <td data-label="الزيادة" className="is-ok">{money(row.score.excess)}</td>
                <td data-label="مفتوحة">{row.openCases}{row.overdue > 0 ? <small className="is-bad"> (متأخرة {row.overdue})</small> : null}</td>
                <td data-label="اعتماد">{row.approved ? <span className="staff-audit-pill is-ok">معتمدة</span> : "—"}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
      <p className="staff-audit-hint">العلامة وحدها لا تعني إثبات سرقة أو استحقاق حسم مالي. عند قلة العينات لا ترتّب الموظفين على أساس النسبة وحدها.</p>
    </div>
  );
}

function stateLabel(score: StaffAuditScore) {
  if (score.state === "Final") return <span className="staff-audit-pill is-ok">مكتملة</span>;
  if (score.state === "Preliminary") return <span className="staff-audit-pill is-ask">أولية</span>;
  return <span className="staff-audit-pill is-na">لا علامة</span>;
}

function ScoreBadge({ score }: { score: StaffAuditScore }) {
  return (
    <span className="staff-audit-score">
      <strong>{scoreText(score.score)}</strong>
      {score.grade ? <small>{score.grade}</small> : null}
    </span>
  );
}

function EmployeeCard({ client, session, setup, deviceBranchId, employeeId, role, month, branchId }: {
  client: StaffAuditClient;
  session: DeviceSession;
  setup: StaffAuditSetup;
  deviceBranchId: string;
  employeeId: string;
  role: string;
  month: string;
  branchId: string;
}) {
  const [data, setData] = useState<StaffAuditChecks | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
  const [editing, setEditing] = useState<StaffAuditCheck | "new" | null>(null);
  const [historyOf, setHistoryOf] = useState<StaffAuditCheck | null>(null);
  const [approving, setApproving] = useState(false);
  const request = useRef(0);

  const load = useCallback(async () => {
    const id = ++request.current;
    setLoading(true);
    setError("");
    try {
      const value = await client.checks(employeeId, role, month, branchId);
      if (request.current === id) setData(value);
    } catch (caught) {
      if (request.current === id) setError(caught instanceof Error ? caught.message : "تعذر تحميل الفحوص.");
    } finally {
      if (request.current === id) setLoading(false);
    }
  }, [client, employeeId, role, month, branchId]);

  useEffect(() => { setInfo(""); void load(); }, [load]);

  async function approve() {
    setApproving(true);
    setError("");
    try {
      const result = await client.approve(employeeId, role, month);
      setInfo(result.message);
      await load();
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر اعتماد العلامة.");
    } finally {
      setApproving(false);
    }
  }

  const card = data?.role ?? setup.roles.find((row) => row.code === role);
  const score = data?.score;

  return (
    <div className="staff-audit-body" style={{ position: "relative" }}>
      {loading && !data ? <Waiting label="جاري تحميل البطاقة…" /> : null}
      {loading && data ? <Waiting variant="overlay" label="جاري التحديث…" /> : null}
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {info ? <p className="update-result is-ok" role="status">{info}</p> : null}
      {card ? <p className="staff-audit-goal"><strong>{card.name}:</strong> {card.goal}</p> : null}

      {score ? (
        <div className="staff-audit-summary">
          <div className={`staff-audit-big ${score.state === "Final" ? "is-final" : ""}`}>
            <span>العلامة من 100</span>
            <strong>{scoreText(score.score)}</strong>
            <small>{score.grade ? `${score.grade} — ${score.action}` : score.stateText}</small>
          </div>
          <div className="staff-audit-facts">
            <span>{stateLabel(score)} {score.stateText}</span>
            <span>التغطية: <b>{score.coverage.toFixed(1)}٪</b> ({score.decided} محسوم من {score.required} مطلوب، {score.pending} معلّق)</span>
            <span>العجز: <b className="is-bad">{money(score.shortage)}</b> · الزيادة: <b className="is-ok">{money(score.excess)}</b></span>
            {score.severeCount > 0 ? <span className="staff-audit-severe"><TriangleAlert aria-hidden="true" />{score.severeCount} مخالفة جسيمة: تنبيه مستقل مهما ارتفعت العلامة</span> : null}
            {data?.approval ? (
              <span className="staff-audit-pill is-ok"><BadgeCheck aria-hidden="true" />معتمدة {data.approval.score.toFixed(1)} — {data.approval.approvedBy} — {stamp(data.approval.approvedAt)}</span>
            ) : data?.canApprove ? (
              <button type="button" className="primary-button" disabled={approving} onClick={() => void approve()}><BadgeCheck aria-hidden="true" />اعتماد العلامة</button>
            ) : setup.canApprove && score.state === "Final" && !data?.isSelf && branchId ? (
              <small className="staff-audit-hint">للاعتماد اختر «كل الفروع» لتُحسب كل فحوص الموظف.</small>
            ) : null}
          </div>
        </div>
      ) : null}

      <StaffTaskRates session={session} employeeId={employeeId} month={month} />
      {score && card ? (
        <div className="staff-audit-table is-items">
          <table>
            <thead><tr><th>البند</th><th>الوزن</th><th>المطابق من المحسوم</th><th>معلّق</th><th>النقاط</th></tr></thead>
            <tbody>
              {score.items.map((item) => (
                <tr key={item.code} className={item.state === "Excluded" ? "is-closed" : undefined}>
                  <td data-label="البند"><strong>{item.name}</strong><small className="staff-audit-sub">{card.items.find((row) => row.code === item.code)?.check}</small></td>
                  <td data-label="الوزن">{item.weight}</td>
                  <td data-label="المطابق من المحسوم">{item.state === "Excluded" ? "لا ينطبق" : `${item.matched} من ${item.decided}`}</td>
                  <td data-label="معلّق">{item.pending}</td>
                  <td data-label="النقاط">{item.points == null ? (item.state === "Missing" ? <span className="staff-audit-pill is-ask">بلا فحص محسوم</span> : "—") : item.points.toFixed(1)}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      ) : null}

      <div className="staff-audit-actions">
        <h3>الفحوص ({data?.checks.length ?? 0})</h3>
        {data?.isSelf ? <small className="staff-audit-hint">لا تدقق عملك بنفسك: يسجّل فحوصك مدقق آخر.</small> : (
          <button type="button" className="primary-button" onClick={() => { setInfo(""); setEditing("new"); }}><ClipboardPlus aria-hidden="true" />فحص جديد</button>
        )}
      </div>
      <div className="staff-audit-table">
        <table>
          <thead>
            <tr><th>التاريخ</th><th>البند</th><th>المرجع</th><th>المتوقع</th><th>الفعلي</th><th>الفرق</th><th>النتيجة</th><th>المتابعة</th><th>المدققة</th><th>إجراءات</th></tr>
          </thead>
          <tbody>
            {data && data.checks.length === 0 ? <tr><td colSpan={10} className="staff-audit-empty">لا فحوص لهذا الموظف بهذه الصفة في الشهر.</td></tr> : null}
            {(data?.checks ?? []).map((check) => (
              <tr key={check.checkId}>
                <td data-label="التاريخ">{check.checkDate}{check.branchName ? <small className="staff-audit-sub">{check.branchName}{check.stationNumber ? ` · نقطة ${check.stationNumber}` : ""}</small> : null}</td>
                <td data-label="البند">{check.itemName}</td>
                <td data-label="المرجع">{check.reference ?? "—"}{check.methods ? <small className="staff-audit-sub">{check.methods}</small> : null}</td>
                <td data-label="المتوقع">{num(check.expected)}</td>
                <td data-label="الفعلي">{num(check.actual)}</td>
                <td data-label="الفرق" className={check.difference == null ? "" : check.difference < 0 ? "is-bad" : check.difference > 0 ? "is-ok" : ""}>{num(check.difference)}</td>
                <td data-label="النتيجة">
                  <span className={`staff-audit-pill ${STATUS_CLASS[check.status]}`}>{check.statusText}</span>
                  {check.status === "Mismatch" ? <small className="staff-audit-sub">{check.responsible ? "ثبتت مسؤوليته" : "المسؤولية لم تُحسم"}{check.severe ? " · جسيمة" : ""}</small> : null}
                  {check.note ? <small className="staff-audit-sub">{check.note}</small> : null}
                </td>
                <td data-label="المتابعة">
                  {check.followUp ? FOLLOW_UP_TEXT[check.followUp] : "—"}
                  {check.assigneeName || check.dueDate ? <small className={check.overdue ? "staff-audit-sub is-bad" : "staff-audit-sub"}>{check.assigneeName ?? ""}{check.dueDate ? ` · مهلة ${check.dueDate}` : ""}{check.overdue ? " · متأخرة" : ""}</small> : null}
                </td>
                <td data-label="المدققة">{check.auditorName}{check.updatedByName ? <small className="staff-audit-sub">عدّل: {check.updatedByName}</small> : null}</td>
                <td data-label="إجراءات">
                  <div className="staff-audit-row-actions">
                    {data?.isSelf ? null : <button type="button" onClick={() => { setInfo(""); setEditing(check); }}><PencilLine aria-hidden="true" />تعديل</button>}
                    <button type="button" onClick={() => setHistoryOf(check)}><History aria-hidden="true" />السجل</button>
                  </div>
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>

      {editing && card ? (
        <CheckDialog
          setup={setup}
          card={card}
          check={editing === "new" ? null : editing}
          employeeId={employeeId}
          defaultBranchId={branchId || setup.scopedBranchId || (setup.branches.some((row) => row.id === deviceBranchId) ? deviceBranchId : "")}
          onCancel={() => setEditing(null)}
          onSave={async (input) => {
            const result = await client.save(input, editing === "new" ? undefined : editing.checkId);
            setEditing(null);
            setInfo(result.message);
            await load();
          }}
        />
      ) : null}
      {historyOf ? <HistoryDialog client={client} check={historyOf} onClose={() => setHistoryOf(null)} /> : null}
    </div>
  );
}

function CheckDialog({ setup, card, check, employeeId, defaultBranchId, onCancel, onSave }: {
  setup: StaffAuditSetup;
  card: StaffAuditRole;
  check: StaffAuditCheck | null;
  employeeId: string;
  defaultBranchId: string;
  onCancel: () => void;
  onSave: (input: StaffAuditCheckInput) => Promise<void>;
}) {
  const [itemCode, setItemCode] = useState(check?.itemCode ?? card.items[0]?.code ?? "");
  const [checkDate, setCheckDate] = useState(check?.checkDate ?? todayText());
  const [branchId, setBranchId] = useState(check?.branchId ?? defaultBranchId);
  const [station, setStation] = useState(check?.stationNumber ? String(check.stationNumber) : "");
  const [reference, setReference] = useState(check?.reference ?? "");
  const [methods, setMethods] = useState<string[]>(check?.methods ? check.methods.split("، ").filter(Boolean) : []);
  const [expected, setExpected] = useState(check?.expected != null ? String(check.expected) : "");
  const [actual, setActual] = useState(check?.actual != null ? String(check.actual) : "");
  const [status, setStatus] = useState<StaffAuditStatus>(check?.status ?? "Pending");
  const [responsible, setResponsible] = useState(check?.responsible ?? false);
  const [severe, setSevere] = useState(check?.severe ?? false);
  const [followUp, setFollowUp] = useState(check?.followUp ?? "");
  const [note, setNote] = useState(check?.note ?? "");
  const [evidence, setEvidence] = useState(check?.evidence ?? "");
  const [assignee, setAssignee] = useState(check?.assigneeName ?? "");
  const [dueDate, setDueDate] = useState(check?.dueDate ?? "");
  const [pending, setPending] = useState(false);
  const [error, setError] = useState("");

  const item = card.items.find((row) => row.code === itemCode);
  const parse = (value: string) => {
    const text = value.trim().replace(",", ".");
    if (!text) return null;
    const number = Number(text);
    return Number.isFinite(number) ? number : Number.NaN;
  };
  const expectedValue = parse(expected);
  const actualValue = parse(actual);
  const diff = expectedValue != null && actualValue != null && !Number.isNaN(expectedValue) && !Number.isNaN(actualValue) ? difference(expectedValue, actualValue) : null;
  const needsNote = status === "Mismatch" || status === "Inquiry" || status === "NotApplicable";

  async function submit() {
    if (Number.isNaN(expectedValue) || Number.isNaN(actualValue)) {
      setError("المتوقع والفعلي أرقام فقط.");
      return;
    }
    if (needsNote && !note.trim()) {
      setError(status === "NotApplicable" ? "اكتب سبب «لا ينطبق» لاعتماده." : "اكتب الملاحظة: ما الذي اختلف أو ما الدليل المطلوب.");
      return;
    }
    setPending(true);
    setError("");
    try {
      await onSave({
        employeeId,
        role: card.code,
        itemCode,
        branchId: branchId || null,
        stationNumber: station.trim() ? Number(station) || null : null,
        checkDate,
        reference,
        methods: methods.join("، "),
        expected: expectedValue,
        actual: actualValue,
        status,
        responsible: status === "Mismatch" && responsible,
        severe: status === "Mismatch" && severe,
        followUp: followUp as StaffAuditCheckInput["followUp"],
        note,
        evidence,
        assigneeName: assignee,
        dueDate: dueDate || null,
      });
    } catch (caught) {
      setError(caught instanceof Error ? caught.message : "تعذر حفظ الفحص.");
      setPending(false);
    }
  }

  return (
    <div className="staff-audit-backdrop" role="presentation">
      <div className="staff-audit-dialog" role="dialog" aria-modal="true" aria-label={check ? "تعديل الفحص" : "فحص جديد"}>
        <h3>{check ? "تعديل الفحص" : "فحص جديد"} — {card.name}</h3>
        <div className="staff-audit-form">
          <label className="is-wide">البند والوزن
            <select value={itemCode} onChange={(event) => setItemCode(event.target.value)}>
              {card.items.map((row) => <option key={row.code} value={row.code}>{row.name} • {row.weight}</option>)}
            </select>
          </label>
          {item ? (
            <div className="staff-audit-guide is-wide">
              <p><b>اقرئي وتحققي:</b> {item.check}</p>
              <p><b>أدخلي النتيجة:</b> {item.record}</p>
            </div>
          ) : null}
          <label>تاريخ العملية<input type="date" value={checkDate} max={todayText()} onChange={(event) => setCheckDate(event.target.value)} /></label>
          <label>الفرع
            <select value={branchId} disabled={!setup.canManageAll} onChange={(event) => setBranchId(event.target.value)}>
              {setup.canManageAll ? <option value="">بلا فرع (مركزي)</option> : null}
              {setup.branches.map((branch) => <option key={branch.id} value={branch.id}>{branch.name}</option>)}
            </select>
          </label>
          <label>رقم النقطة<input inputMode="numeric" value={station} onChange={(event) => setStation(event.target.value.replace(/[^0-9]/g, ""))} /></label>
          <label className="is-wide">المرجع (رقم الحركة أو الفاتورة، أو فترة الكاميرا)<input value={reference} maxLength={150} onChange={(event) => setReference(event.target.value)} /></label>
          <fieldset className="is-wide staff-audit-methods">
            <legend>طريقة التحقق</legend>
            {VERIFY_METHODS.map((method) => (
              <label key={method}>
                <input
                  type="checkbox"
                  checked={methods.includes(method)}
                  onChange={(event) => setMethods((current) => event.target.checked ? [...current, method] : current.filter((row) => row !== method))}
                />
                {method}
              </label>
            ))}
          </fieldset>
          <label>المتوقع (مبلغ أو كمية)<input inputMode="decimal" value={expected} onChange={(event) => setExpected(event.target.value)} /></label>
          <label>الفعلي الثابت<input inputMode="decimal" value={actual} placeholder="فارغ إن تعذّر التحقق" onChange={(event) => setActual(event.target.value)} /></label>
          <p className="staff-audit-diff is-wide">
            الفرق (الفعلي − المتوقع): <b className={diff == null ? "" : diff < 0 ? "is-bad" : diff > 0 ? "is-ok" : ""}>{diff == null ? "—" : `${num(diff)}${diff < 0 ? " عجز" : diff > 0 ? " زيادة" : ""}`}</b>
            <small> الصفر يعني صفراً حقيقياً. إن تعذّر التحقق اترك الفعلي فارغاً.</small>
          </p>
          <fieldset className="is-wide staff-audit-statuses">
            <legend>النتيجة</legend>
            {setup.statuses.map((row) => (
              <label key={row.code} className={`staff-audit-pill ${STATUS_CLASS[row.code]} ${status === row.code ? "is-chosen" : ""}`}>
                <input type="radio" name="staff-audit-status" checked={status === row.code} onChange={() => setStatus(row.code)} />
                {row.name}
              </label>
            ))}
          </fieldset>
          {status === "Mismatch" ? (
            <div className="is-wide staff-audit-checks">
              <label><input type="checkbox" checked={responsible} onChange={(event) => setResponsible(event.target.checked)} />ثبتت مسؤولية هذا الموظف بعد المراجعة (يُخصم من علامته)</label>
              <label><input type="checkbox" checked={severe} onChange={(event) => setSevere(event.target.checked)} />مخالفة جسيمة (تنبيه مستقل)</label>
              <small className="staff-audit-hint">إن كان الخطأ تقنياً أو بعهدة شخص آخر لا تؤشري المسؤولية: يبقى الفحص معلّقاً ولا يُخصم.</small>
            </div>
          ) : null}
          <label className="is-wide">الملاحظة{needsNote ? " (مطلوبة)" : ""}<textarea rows={2} maxLength={1000} value={note} onChange={(event) => setNote(event.target.value)} placeholder="اكتبي ما شاهدتِه دون اتهام" /></label>
          <label className="is-wide">مرجع الدليل وتوقيته<input value={evidence} maxLength={500} onChange={(event) => setEvidence(event.target.value)} /></label>
          <label>المتابِع<input value={assignee} maxLength={150} onChange={(event) => setAssignee(event.target.value)} /></label>
          <label>المهلة<input type="date" value={dueDate} onChange={(event) => setDueDate(event.target.value)} /></label>
          <label>حالة المتابعة
            <select value={followUp} onChange={(event) => setFollowUp(event.target.value as typeof followUp)}>
              <option value="">—</option>
              <option value="Referred">محال للإدارة</option>
              <option value="Corrected">تم التصحيح</option>
            </select>
          </label>
        </div>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="staff-audit-dialog-actions">
          <button type="button" className="primary-button" disabled={pending} onClick={() => void submit()}>حفظ</button>
          <button type="button" className="ghost-button" disabled={pending} onClick={onCancel}>رجوع</button>
        </div>
        {pending ? <Waiting variant="overlay" label="جاري الحفظ…" /> : null}
      </div>
    </div>
  );
}

function HistoryDialog({ client, check, onClose }: { client: StaffAuditClient; check: StaffAuditCheck; onClose: () => void }) {
  const [rows, setRows] = useState<StaffAuditHistoryRow[] | null>(null);
  const [error, setError] = useState("");
  useEffect(() => {
    let alive = true;
    client.history(check.checkId).then((value) => { if (alive) setRows(value.rows); }).catch((caught: unknown) => {
      if (alive) setError(caught instanceof Error ? caught.message : "تعذر تحميل السجل.");
    });
    return () => { alive = false; };
  }, [client, check.checkId]);

  return (
    <div className="staff-audit-backdrop" role="presentation">
      <div className="staff-audit-dialog" role="dialog" aria-modal="true" aria-label="سجل الفحص">
        <h3>سجل الفحص — {check.itemName} — {check.checkDate}</h3>
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        {!rows && !error ? <Waiting label="جاري التحميل…" /> : null}
        <ol className="staff-audit-history">
          {(rows ?? []).map((row, index) => (
            <li key={index}>
              <strong>{row.action === "Create" ? "إنشاء" : "تعديل"} — {row.changedBy} — {stamp(row.changedAt)}</strong>
              <ul>
                {Object.entries(row.changes).map(([field, change]) => (
                  <li key={field}>{FIELD_NAMES[field] ?? field}: {row.action === "Create" ? change.to ?? "—" : `${change.from ?? "—"} ← ${change.to ?? "—"}`}</li>
                ))}
              </ul>
            </li>
          ))}
        </ol>
        <div className="staff-audit-dialog-actions">
          <button type="button" className="ghost-button" onClick={onClose}>إغلاق</button>
        </div>
      </div>
    </div>
  );
}
