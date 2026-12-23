import type {
  AttendanceCheck,
  AttendanceComparison,
  AttendanceDay,
  AttendanceLogEntry,
  AttendancePeriod,
  AttendanceRequest,
  AttendanceSummary,
  ManagedAttendance,
  RequestKind,
  RequestStatus,
  SettingValues,
} from "../api/attendance";
import { shortDate } from "../dateFormat";

/** الوقت دائماً بتوقيت المحل القادم من الخادم، لا بتوقيت الجهاز. */
export function clock(value: string | number | null | undefined, timeZone: string): string {
  if (value === null || value === undefined) return "—";
  return new Intl.DateTimeFormat("en-GB", { hour: "2-digit", minute: "2-digit", hourCycle: "h23", timeZone }).format(new Date(value));
}

/** «08:15 صباحاً» للبطاقة. */
export function clock12(value: string, timeZone: string): string {
  const [hour, minute] = clock(value, timeZone).split(":").map(Number);
  return `${String(hour % 12 || 12).padStart(2, "0")}:${String(minute).padStart(2, "0")} ${hour < 12 ? "صباحاً" : "مساءً"}`;
}

/** اليوم yyyy-mm-dd بتوقيت المحل. */
export function dayIn(value: string | number, timeZone: string): string {
  return new Intl.DateTimeFormat("en-CA", { year: "numeric", month: "2-digit", day: "2-digit", timeZone }).format(new Date(value));
}

export function stampIn(value: string, timeZone: string): string {
  return `${shortDate(dayIn(value, timeZone))} ${clock(value, timeZone)}`;
}

/** «176:00»: لا يعود إلى الصفر بعد 24 ساعة. */
export function duration(minutes: number | null | undefined): string {
  if (minutes === null || minutes === undefined) return "—";
  return `${Math.floor(minutes / 60)}:${String(minutes % 60).padStart(2, "0")}`;
}

function counted(count: number, one: string, two: string, few: string, many: string): string {
  if (count === 1) return one;
  if (count === 2) return two;
  return `${count} ${count >= 3 && count <= 10 ? few : many}`;
}

/** «8 ساعات» أو «7:45 ساعة». */
export function hoursText(minutes: number | null | undefined): string {
  if (minutes === null || minutes === undefined) return "—";
  return minutes % 60 === 0 && minutes > 0 ? counted(minutes / 60, "ساعة واحدة", "ساعتان", "ساعات", "ساعة") : `${duration(minutes)} ساعة`;
}

export const daysText = (count: number) => (count === 0 ? "لا يوجد" : counted(count, "يوم واحد", "يومان", "أيام", "يوماً"));

function utcDay(day: string): Date {
  return new Date(`${day}T00:00:00Z`);
}

export function weekday(day: string): string {
  return new Intl.DateTimeFormat("ar", { weekday: "long", timeZone: "UTC" }).format(utcDay(day));
}

/** «ديسمبر 2026». */
export function monthTitle(day: string): string {
  const names = ["يناير", "فبراير", "مارس", "أبريل", "مايو", "يونيو", "يوليو", "أغسطس", "سبتمبر", "أكتوبر", "نوفمبر", "ديسمبر"];
  return `${names[Number(day.slice(5, 7)) - 1]} ${day.slice(0, 4)}`;
}

export function addDays(day: string, count: number): string {
  const date = utcDay(day);
  date.setUTCDate(date.getUTCDate() + count);
  return date.toISOString().slice(0, 10);
}

export interface DayRange { from: string; to: string }

/** الشهر الذي فيه هذا اليوم، منقولاً بعدد من الأشهر. */
export function monthRange(day: string, shift = 0): DayRange {
  const [year, month] = day.split("-").map(Number);
  const iso = (date: Date) => date.toISOString().slice(0, 10);
  return { from: iso(new Date(Date.UTC(year, month - 1 + shift, 1))), to: iso(new Date(Date.UTC(year, month + shift, 0))) };
}

/** الفترات الجاهزة. الأسبوع يبدأ السبت. */
export function presetRanges(today: string): { label: string; range: DayRange }[] {
  const saturday = addDays(today, -((utcDay(today).getUTCDay() + 1) % 7));
  return [
    { label: "اليوم", range: { from: today, to: today } },
    { label: "أمس", range: { from: addDays(today, -1), to: addDays(today, -1) } },
    { label: "هذا الأسبوع", range: { from: saturday, to: addDays(saturday, 6) } },
    { label: "هذا الشهر", range: monthRange(today) },
    { label: "الشهر السابق", range: monthRange(today, -1) },
  ];
}

export function rangeText(range: DayRange, today: string): string {
  const preset = presetRanges(today).find((entry) => entry.range.from === range.from && entry.range.to === range.to);
  if (preset) return preset.label;
  const month = monthRange(range.from);
  if (month.from === range.from && month.to === range.to) return monthTitle(range.from);
  return range.from === range.to ? shortDate(range.from) : `${shortDate(range.from)} – ${shortDate(range.to)}`;
}

export const isOn = (settings: SettingValues, key: string) => settings[key]?.on === true;

export const KIND_TEXT: Record<RequestKind, string> = { In: "نسيان الحضور", Out: "نسيان الانصراف", Both: "نسيان الحضور والانصراف", Fix: "تصحيح وقت" };
export const STATUS_TEXT: Record<RequestStatus, string> = { Pending: "بانتظار الموافقة", Approved: "تمت الموافقة", Rejected: "مرفوض", Cancelled: "تم الإلغاء" };
export const SOURCE_TEXT: Record<string, string> = { Punch: "تسجيل مباشر", Correction: "طلب تصحيح", Manual: "حركة يدوية", Auto: "إغلاق تلقائي", Requested: "طلب ينتظر الموافقة" };

/** حضور فُتح بطلب «نسيت الحضور» ولم يُعتمد وقته بعد. */
export const startPending = (period: AttendancePeriod) => period.inSource === "Requested";

/** «08:00 – 16:00». ما لم يُحدد «—». */
export function spanText(inAt: string | null, outAt: string | null, timeZone: string): string {
  return `${clock(inAt, timeZone)} – ${clock(outAt, timeZone)}`;
}

/** الوقت المطلوب: ما طلبه الموظف فقط. */
export function requestedText(request: AttendanceRequest, timeZone: string): string {
  if (request.newIn && request.newOut) return spanText(request.newIn, request.newOut, timeZone);
  if (request.newIn) return `حضور ${clock(request.newIn, timeZone)}`;
  return `انصراف ${clock(request.newOut, timeZone)}`;
}

/** المصدر الذي يستحق الإظهار: أي طرف لم يُسجَّل مباشرة. */
export function sourceText(period: AttendancePeriod): string {
  const changed = [period.inSource, period.outSource].filter((source): source is string => !!source && source !== "Punch");
  return changed.length ? [...new Set(changed)].map((source) => SOURCE_TEXT[source] ?? source).join("، ") : SOURCE_TEXT.Punch;
}

export const isCorrected = (period: AttendancePeriod) => [period.inSource, period.outSource].some((source) => !!source && source !== "Punch" && source !== "Requested");

export const CHECK_TEXT: Record<string, string> = { qr: "رمز الفرع", network: "شبكة الفرع", device: "جهاز معتمد", location: "الموقع", pin: "رمز الدوام", photo: "صورة", fingerprint: "بصمة" };

/** «خارج الفرع» يغلب ما سواه، وإلا ما تم التحقق به. */
export function checkText(checks: AttendanceCheck[]): string {
  if (!checks.length) return "—";
  if (checks.some((check) => check.outside)) return "خارج الفرع";
  const methods = [...new Set(checks.flatMap((check) => check.methods.split(",").filter(Boolean)))];
  return methods.map((method) => CHECK_TEXT[method] ?? method).join("، ") || "بلا تحقق";
}

/** «بعد 1:20» أو «قبل 0:10» بالنسبة لوقت الدوام. */
export function gapText(minutes: number | null): string {
  if (minutes === null) return "—";
  return minutes === 0 ? "مطابق" : `${minutes > 0 ? "بعد" : "قبل"} ${duration(Math.abs(minutes))}`;
}

/** ما يُسأل عنه في مقارنة الدوام بالبيع. */
export function comparisonProblems(row: AttendanceComparison, zone: string): { key: string; problem: string; detail: string }[] {
  return [
    ...(row.firstFar ? [{ key: "first", problem: "فرق كبير بين الحضور وأول بيع", detail: `حضور ${clock(row.inAt, zone)} وأول بيع ${clock(row.firstSale, zone)}` }] : []),
    ...(row.lastFar ? [{ key: "last", problem: "فرق كبير بين الانصراف وآخر بيع", detail: `انصراف ${clock(row.outAt, zone)} وآخر بيع ${clock(row.lastSale, zone)}` }] : []),
  ];
}

const isForgotten = (request: AttendanceRequest) => request.kind !== "Fix" && (request.status === "Pending" || request.status === "Approved");

/** نفس قاعدة الخادم (AttendanceRules.Summarize) على ما بقي بعد الفلاتر: المكتمل وحده في المجموع والمتوسط. */
export function summarize(periods: AttendancePeriod[], requests: AttendanceRequest[]): AttendanceSummary {
  const completed = periods.filter((period) => period.state === "Completed");
  const minutes = completed.reduce((total, period) => total + (period.minutes ?? 0), 0);
  const completedDays = new Set(completed.map((period) => period.workDate)).size;
  return {
    workDays: new Set(periods.map((period) => period.workDate)).size,
    completedMinutes: minutes,
    averageMinutes: completedDays ? Math.round(minutes / completedDays) : null,
    runningMinutes: periods.filter((period) => period.state === "Working").reduce((total, period) => total + (period.minutes ?? 0), 0),
    incomplete: periods.filter((period) => period.state === "Incomplete" || period.state === "Estimated").length,
    forgotten: requests.filter(isForgotten).length,
    corrected: periods.filter(isCorrected).length,
  };
}

export interface DisciplineLine {
  employeeId: string;
  name: string;
  days: number;
  absent: number;
  lateCount: number;
  late: number;
  earlyCount: number;
  early: number;
  overtime: number;
  shortage: number;
  required: number;
  actual: number;
  /** أيام فيها دوام غير مكتمل أو طلب معلق: لا نتيجة نهائية قبل إغلاقها. */
  open: number;
}

/** سطر لكل موظف من نتائج أيامه. اليوم الحالي لا يدخل في «المطلوب والفعلي» لأنه لم ينته. */
export function disciplineLines(days: AttendanceDay[], today: string): DisciplineLine[] {
  const lines = new Map<string, DisciplineLine>();
  for (const day of days) {
    const line = lines.get(day.employeeId) ?? {
      employeeId: day.employeeId, name: day.employeeName, days: 0, absent: 0, lateCount: 0, late: 0, earlyCount: 0, early: 0, overtime: 0, shortage: 0, required: 0, actual: 0, open: 0,
    };
    lines.set(day.employeeId, line);
    line.days += 1;
    line.absent += day.absent ? 1 : 0;
    line.lateCount += day.late ? 1 : 0;
    line.late += day.late;
    line.earlyCount += day.early ? 1 : 0;
    line.early += day.early;
    line.overtime += day.overtime;
    line.shortage += day.shortage;
    if (day.date >= today) continue;
    line.open += day.open ? 1 : 0;
    if (day.required === null) continue;
    line.required += day.required;
    line.actual += day.actual ?? 0;
  }
  return [...lines.values()].sort((a, b) => a.name.localeCompare(b.name, "ar"));
}

/** «+1:30» أو «-0:45»، والعلامة قبل الرقم في النص العربي. */
export const signed = (minutes: number) => (minutes === 0 ? "0:00" : `\u200e${minutes > 0 ? "+" : "-"}${duration(Math.abs(minutes))}`);

export type DailyState = "working" | "done" | "none" | "incomplete" | "elsewhere" | "absent";
export const DAILY_TEXT: Record<DailyState, string> = {
  working: "على رأس العمل",
  done: "أنهى دوامه",
  none: "لم يسجل",
  incomplete: "غير مكتمل",
  elsewhere: "سجّل في فرع آخر",
  absent: "غائب",
};

export interface DailyRow {
  employeeId: string;
  name: string;
  branchId: string | null;
  branch: string;
  inAt: string | null;
  outAt: string | null;
  minutes: number | null;
  state: DailyState;
  late: number;
  periods: AttendancePeriod[];
}

/** صف لكل موظف في يوم واحد. «لم يسجل» لا تعني غائباً: «غائب» تأتي من الخادم عند تفعيل احتساب الغياب. */
export function dailyRows(data: ManagedAttendance): DailyRow[] {
  const day = data.from;
  // دوام بدأ أمس وما زال جارياً يُعد مع اليوم.
  const periods = [...data.periods, ...(day === data.today ? data.working.filter((period) => !data.periods.some((known) => known.id === period.id)) : [])];
  const branchName = (id: string | null) => data.branches.find((branch) => branch.id === id)?.name ?? "—";
  const people = new Map(data.employees.map((employee) => [employee.id, { name: employee.name, branchId: employee.branchId }]));
  for (const period of periods) if (!people.has(period.employeeId)) people.set(period.employeeId, { name: period.employeeName, branchId: period.branchId });
  return [...people].map(([employeeId, person]) => {
    const own = periods.filter((period) => period.employeeId === employeeId).sort((a, b) => a.inAt.localeCompare(b.inAt));
    const result = data.days.find((entry) => entry.employeeId === employeeId && entry.date === day);
    const state: DailyState = own.some((period) => period.state === "Working") ? "working"
      : own.some((period) => period.state === "Incomplete" || period.state === "Estimated") ? "incomplete"
        : own.length ? "done"
          : data.elsewhere.includes(employeeId) ? "elsewhere" : result?.absent ? "absent" : "none";
    const last = own.at(-1);
    const branchId = last?.branchId ?? person.branchId;
    const known = own.filter((period) => period.minutes !== null && period.state !== "Estimated" && period.state !== "Unapproved");
    return {
      employeeId,
      name: person.name,
      branchId,
      branch: last?.branchName || branchName(branchId),
      inAt: own[0]?.inAt ?? null,
      outAt: state === "done" ? last?.outAt ?? null : null,
      minutes: known.length ? known.reduce((total, period) => total + (period.minutes ?? 0), 0) : null,
      state,
      late: result?.late ?? 0,
      periods: own,
    };
  });
}

/** دوام جارٍ أطول من هذا يستحق نظرة المسؤول. */
const LONG_MINUTES = 12 * 60;
const REPEATED = 3;

export interface AttendanceIssue {
  key: string;
  employeeId: string;
  employeeName: string;
  branchId: string;
  branchName: string;
  date: string;
  problem: string;
  detail: string;
  action: string;
  request?: AttendanceRequest;
  period?: AttendancePeriod;
  /** يُعالج بفتح سجل التعديلات لهذا الموظف. */
  showLog?: boolean;
}

/** «الاستثناءات والمشكلات»: ما يحتاج تدخل الإدارة فقط. */
export function attendanceIssues(data: ManagedAttendance, log: AttendanceLogEntry[]): AttendanceIssue[] {
  const zone = data.timeZone;
  const branchName = (id: string) => data.branches.find((branch) => branch.id === id)?.name ?? "—";
  const base = (row: AttendancePeriod | AttendanceRequest) => ({ employeeId: row.employeeId, employeeName: row.employeeName, branchId: row.branchId, branchName: row.branchName, date: row.workDate });
  const inRange = (day: string) => day >= data.from && day <= data.to;
  const issues: AttendanceIssue[] = data.requests.filter((request) => request.status === "Pending").map((request) => ({
    ...base(request), key: `request-${request.id}`, problem: `${KIND_TEXT[request.kind]} – طلب معلق`, detail: requestedText(request, zone), action: "اقبل الطلب أو ارفضه", request,
  }));
  for (const period of data.incomplete) {
    if (period.state === "Estimated") {
      issues.push({ ...base(period), key: `estimated-${period.id}`, problem: "انصراف تقديري (إغلاق تلقائي)", detail: spanText(period.inAt, period.outAt, zone), action: "اعتمد الوقت أو صححه", period });
      continue;
    }
    issues.push({ ...base(period), key: `incomplete-${period.id}`, problem: "دوام بلا انصراف", detail: `حضور ${clock(period.inAt, zone)} ولا يوجد انصراف`, action: "أدخل وقت الانصراف بعد التأكد منه", period });
  }
  for (const period of data.working.filter((entry) => (entry.minutes ?? 0) >= LONG_MINUTES)) {
    issues.push({ ...base(period), key: `long-${period.id}`, problem: "دوام مفتوح مدة طويلة", detail: `منذ ${stampIn(period.inAt, zone)} (${duration(period.minutes)})`, action: "تأكد أن الموظف ما زال على رأس العمل", period });
  }
  const ordered = [...data.periods].sort((a, b) => a.employeeId.localeCompare(b.employeeId) || a.inAt.localeCompare(b.inAt));
  ordered.forEach((period, index) => {
    const before = ordered[index - 1];
    if (before?.employeeId === period.employeeId && before.outAt && before.outAt > period.inAt) {
      issues.push({ ...base(period), key: `overlap-${period.id}`, problem: "حركات متداخلة", detail: `${spanText(before.inAt, before.outAt, zone)} مع ${spanText(period.inAt, period.outAt, zone)}`, action: "صحح وقت إحدى الفترتين", period });
    }
    if (period.inSource === "Manual" || period.outSource === "Manual") {
      issues.push({ ...base(period), key: `manual-${period.id}`, problem: "حركة مسجلة يدوياً", detail: spanText(period.inAt, period.outAt, zone), action: "راجع سببها في سجل التعديلات", showLog: true });
    }
  });
  const known = new Map([...data.periods, ...data.working, ...data.incomplete].map((period) => [period.id, period]));
  for (const check of (data.checks ?? []).filter((entry) => entry.outside)) {
    const period = known.get(check.attendanceId);
    if (period) issues.push({ ...base(period), key: `outside-${check.id}`, problem: "تسجيل خارج الفرع", detail: `${check.side === "In" ? "حضور" : "انصراف"} ${clock(check.at, zone)}`, action: "اسأل الموظف عن مكانه" });
  }
  for (const row of data.comparisons ?? []) {
    for (const entry of comparisonProblems(row, zone)) {
      issues.push({ ...entry, key: `${entry.key}-${row.employeeId}-${row.date}`, employeeId: row.employeeId, employeeName: row.employeeName, branchId: row.branchId, branchName: branchName(row.branchId), date: row.date, action: "راجع الوقت مع الموظف" });
    }
  }
  const edits = new Map<string, AttendanceLogEntry[]>();
  for (const entry of log.filter((row) => inRange(row.workDate))) {
    const key = `${entry.employeeId}|${entry.workDate}`;
    edits.set(key, [...(edits.get(key) ?? []), entry]);
  }
  for (const [key, rows] of edits) {
    if (rows.length < REPEATED) continue;
    const [first] = rows;
    issues.push({ key: `edits-${key}`, employeeId: first.employeeId, employeeName: first.employeeName, branchId: first.branchId, branchName: branchName(first.branchId), date: first.workDate, problem: "تكرار التعديلات", detail: `${rows.length} تعديلات على يوم واحد`, action: "راجع سجل التعديلات", showLog: true });
  }
  return issues;
}
