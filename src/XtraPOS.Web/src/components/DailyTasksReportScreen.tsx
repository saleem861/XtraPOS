import { Download, RefreshCw } from "lucide-react";
import { useCallback, useEffect, useMemo, useState } from "react";
import { createDailyTasksClient, type ReportFilter, type ReportGroup, type TaskRates, type TaskReport } from "../api/dailyTasks";
import { PRIORITY_TEXT, rateText, reportCsv } from "../dailyTasks/taskRules";
import { shortDate } from "../dateFormat";
import type { DeviceSession } from "../types/setup";
import { DateInput } from "./DateInput";
import { FloatingFilters } from "./FloatingFilters";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./attendance.css";
import "./dailyTasks.css";

type By = "people" | "tasks" | "days";
const BY: { key: By; label: string; first: string }[] = [
  { key: "people", label: "حسب الموظف", first: "الموظف" }, { key: "tasks", label: "حسب المهمة", first: "المهمة" }, { key: "days", label: "حسب اليوم", first: "اليوم" },
];

function save(name: string, text: string) {
  const url = URL.createObjectURL(new Blob([text], { type: "text/csv;charset=utf-8" }));
  const link = document.createElement("a");
  link.href = url;
  link.download = name;
  document.body.appendChild(link);
  link.click();
  link.remove();
  URL.revokeObjectURL(url);
}

/** «تقارير المهمات»: الأعداد والمؤشرات الثلاثة لمدة، كل مؤشر وحده، مع مقامه. المدير لكل الفروع والمشرف لفروعه. */
export function DailyTasksReportScreen({ session, onBack }: { session: DeviceSession; onBack: () => void }) {
  const client = useMemo(() => createDailyTasksClient(session), [session]);
  const [filter, setFilter] = useState<ReportFilter>({});
  const [data, setData] = useState<TaskReport | null>(null);
  const [by, setBy] = useState<By>("people");
  const [loading, setLoading] = useState(false);
  const [exporting, setExporting] = useState(false);
  const [error, setError] = useState("");
  const set = (change: ReportFilter) => setFilter((current) => ({ ...current, ...change }));

  const load = useCallback(async () => {
    setLoading(true);
    setError("");
    try {
      setData(await client.report(filter));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر تحميل التقرير.");
    } finally {
      setLoading(false);
    }
  }, [client, filter]);
  useEffect(() => { void load(); }, [load]);

  async function exportCsv() {
    setExporting(true);
    setError("");
    try {
      const full = await client.report(filter, true);
      save(`daily-tasks-${full.from}-${full.to}.csv`, reportCsv(full.rows ?? [], full.timeZone));
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "تعذر التصدير.");
    } finally {
      setExporting(false);
    }
  }

  const totals = data?.totals;
  const groups = data ? data[by] : [];
  const picked = [data?.staff.find((entry) => entry.id === filter.employee)?.name, filter.priority ? `أهمية ${PRIORITY_TEXT[Number(filter.priority)]}` : "", data?.templates.find((entry) => entry.id === filter.template)?.name, data?.branches.find((entry) => entry.id === filter.branch)?.name].filter(Boolean).join(" · ");
  return (
    <section className="card settings-screen daily-screen daily-follow daily-report" dir="rtl">
      <ScreenHeader title="تقارير المهمات" onBack={onBack} />
      <FloatingFilters
        className="daily-filters"
        active={!!(filter.branch || filter.employee || filter.priority || filter.template)}
        summary={picked || "كل الفروع والموظفين"}
        resetKey={JSON.stringify(filter)}
        main={<>
          <label><span>من</span><DateInput aria-label="من" value={filter.from || data?.from || ""} max={filter.to || data?.today} onChange={(event) => set({ from: event.target.value })} /></label>
          <label><span>إلى</span><DateInput aria-label="إلى" value={filter.to || data?.to || ""} max={data?.today} onChange={(event) => set({ to: event.target.value })} /></label>
        </>}
      >
        <label><span>الفرع</span>
          <select aria-label="الفرع" value={filter.branch ?? ""} onChange={(event) => set({ branch: event.target.value })}><option value="">كل الفروع</option>{data?.branches.map((entry) => <option key={entry.id} value={entry.id}>{entry.name}</option>)}</select></label>
        <label><span>الموظف</span>
          <select aria-label="الموظف" value={filter.employee ?? ""} onChange={(event) => set({ employee: event.target.value })}><option value="">كل الموظفين</option>{data?.staff.map((entry) => <option key={entry.id} value={entry.id}>{entry.name}</option>)}</select></label>
        <label><span>النموذج</span>
          <select aria-label="النموذج" value={filter.template ?? ""} onChange={(event) => set({ template: event.target.value })}><option value="">كل النماذج</option>{data?.templates.map((entry) => <option key={entry.id} value={entry.id}>{entry.name}</option>)}</select></label>
        <label><span>الأهمية</span>
          <select aria-label="الأهمية" value={filter.priority ?? ""} onChange={(event) => set({ priority: event.target.value })}><option value="">كل المهام</option>{[1, 2, 3].map((value) => <option key={value} value={value}>{PRIORITY_TEXT[value]}</option>)}</select></label>
        <button type="button" className="ghost-button daily-refresh" disabled={loading} onClick={() => void load()}><RefreshCw aria-hidden="true" />تحديث</button>
      </FloatingFilters>
      {error ? <p className="form-error" role="alert">{error}</p> : null}
      {!data && !error ? <Waiting label="جاري تحميل التقرير…" /> : null}
      {data && totals ? (
        <>
          <div className="daily-tiles daily-report-tiles" role="group" aria-label="أعداد المدة">
            <div><small>المستحقة</small><b>{totals.due}</b></div>
            <div className={totals.done ? "is-done" : undefined}><small>المنجزة</small><b>{totals.done}</b></div>
            <div className={totals.late ? "is-late" : undefined}><small>المتأخرة</small><b>{totals.late}</b></div>
            <div className={totals.missed ? "is-unable" : undefined}><small>غير المنجزة</small><b>{totals.missed}</b></div>
            <div className={totals.waiting ? "is-review" : undefined}><small>بانتظار الاعتماد</small><b>{totals.waiting}</b></div>
            <div className={totals.returned ? "is-unable" : undefined}><small>أُعيدت للتصحيح</small><b>{totals.returned}</b></div>
          </div>
          <div className="daily-rates" role="group" aria-label="المؤشرات">
            <RateCard title="نسبة الإنجاز" value={totals.completion} note={totals.due ? `${totals.done} من ${totals.due} مهمة مستحقة` : "لا مهام مستحقة في المدة"} />
            <RateCard title="الالتزام بالوقت" value={totals.commitment} note={totals.due ? `${totals.onTime} من ${totals.due} أُنجزت في موعدها` : "لا مهام مستحقة في المدة"} />
            <RateCard title="جودة التنفيذ" value={totals.quality} note={totals.reviewed ? `مما رُوجع فقط: ${totals.reviewed} من ${totals.delivered} مسلَّمة (${rateText(totals.coverage)})` : "لم تُراجع مهام في المدة"} />
          </div>
          <p className="daily-rate">النسب حسب أوزان المهام.{totals.exempt ? ` المعفاة خارج الحساب: ${totals.exempt}.` : ""}{data.away ? ` مهام من لم يسجل حضوره خارج الحساب: ${data.away}.` : ""}</p>
          <div className="daily-report-bar">
            <div className="daily-report-by" role="group" aria-label="طريقة العرض">
              {BY.map((entry) => <button key={entry.key} type="button" className={by === entry.key ? "is-on" : undefined} aria-pressed={by === entry.key} onClick={() => setBy(entry.key)}>{entry.label}</button>)}
            </div>
            <button type="button" className="ghost-button daily-refresh" disabled={exporting || !totals.due && !totals.exempt && !data.away} onClick={() => void exportCsv()}><Download aria-hidden="true" />{exporting ? "جاري التصدير…" : "تصدير إلى Excel"}</button>
          </div>
          {!groups.length ? <p className="daily-empty">لا توجد مهام بين {shortDate(data.from)} و{shortDate(data.to)}.</p> : (
            <div className="daily-report-table" role="table" aria-label={BY.find((entry) => entry.key === by)!.label}>
              <div className="daily-report-row is-head" role="row">
                {[BY.find((entry) => entry.key === by)!.first, ...COLUMNS.map((column) => column.label)].map((label) => <span key={label} role="columnheader">{label}</span>)}
              </div>
              {groups.map((group) => <GroupRow key={group.key} group={group} day={by === "days"} />)}
            </div>
          )}
        </>
      ) : null}
    </section>
  );
}

const COLUMNS: { label: string; value: (rates: TaskRates) => string | number; tone?: (rates: TaskRates) => string }[] = [
  { label: "المستحقة", value: (rates) => rates.due },
  { label: "المنجزة", value: (rates) => rates.done },
  { label: "المتأخرة", value: (rates) => rates.late, tone: (rates) => (rates.late ? "is-late" : "") },
  { label: "غير المنجزة", value: (rates) => rates.missed, tone: (rates) => (rates.missed ? "is-unable" : "") },
  { label: "الإنجاز", value: (rates) => rateText(rates.completion) },
  { label: "الالتزام", value: (rates) => rateText(rates.commitment) },
  { label: "الجودة", value: (rates) => rateText(rates.quality) },
];

function RateCard({ title, value, note }: { title: string; value: number | null; note: string }) {
  return (
    <div className="daily-rate-card">
      <small>{title}</small>
      <b className={value === null ? "is-none" : undefined}>{rateText(value)}</b>
      {value === null ? null : <span className="daily-rate-line" aria-hidden="true"><i style={{ width: `${Math.min(100, value)}%` }} /></span>}
      <span>{note}</span>
    </div>
  );
}

function GroupRow({ group, day }: { group: ReportGroup; day: boolean }) {
  return (
    <div className="daily-report-row" role="row">
      <span className="daily-report-name" role="cell"><strong>{day ? shortDate(group.name) : group.name}</strong>{group.branch ? <small>{group.branch}</small> : null}</span>
      {COLUMNS.map((column) => <span key={column.label} role="cell" className={column.tone?.(group.rates) || undefined}><small>{column.label}</small><b>{column.value(group.rates)}</b></span>)}
    </div>
  );
}

/**
 * سطر في بطاقة «التدقيق المالي» للموظف: مؤشرات مهماته اليومية في الشهر نفسه. للعلم فقط ولا يدخل في العلامة،
 * فلا تُبنى نتيجة على مهام لم يراجعها أحد. يختفي إن لم تكن له مهام أو لم يكن السجل مفعلاً أو تعذر التحميل.
 */
export function StaffTaskRates({ session, employeeId, month }: { session: DeviceSession; employeeId: string; month: string }) {
  const client = useMemo(() => createDailyTasksClient(session), [session]);
  const [rates, setRates] = useState<TaskRates | null>(null);
  useEffect(() => {
    let live = true;
    setRates(null);
    const [year, number] = month.split("-").map(Number);
    if (!employeeId || !year || !number) return;
    const to = `${month}-${String(new Date(year, number, 0).getDate()).padStart(2, "0")}`;
    client.report({ from: `${month}-01`, to, employee: employeeId }).then((report) => { if (live && report.enabled && report.totals.due) setRates(report.totals); }).catch(() => undefined);
    return () => { live = false; };
  }, [client, employeeId, month]);
  if (!rates) return null;
  return (
    <p className="daily-audit-line">
      <strong>المهمات اليومية في هذا الشهر:</strong> الإنجاز <b>{rateText(rates.completion)}</b> · الالتزام بالوقت <b>{rateText(rates.commitment)}</b> · الجودة <b>{rateText(rates.quality)}</b>
      <small>{rates.done} منجزة من {rates.due} مستحقة{rates.reviewed ? `، ورُوجع ${rates.reviewed}` : ""}. للعلم فقط، ولا تدخل في العلامة.</small>
    </p>
  );
}
