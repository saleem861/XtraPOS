import type { DeviceSession } from "../types/setup";
import { deviceHeaders } from "./client";

export type TaskStatus = "Pending" | "Draft" | "Done" | "Unable" | "Exempt";
/** Waiting: بانتظار الاعتماد. null: لا اعتماد مطلوب. */
export type ReviewState = "Waiting" | "Approved" | "Returned" | "Rejected";
export type FieldKind = "confirm" | "match" | "choice" | "multi" | "checklist" | "inspect" | "number" | "percent" | "text" | "long" | "list" | "date" | "time" | "photo" | "video";

export interface TaskField {
  key: string;
  kind: FieldKind;
  label: string;
  required: boolean;
  options?: string[] | null;
  unit?: string | null;
  min?: number | null;
  max?: number | null;
  askReason?: boolean;
  /** photo: يُسمح بالمعرض، وإلا تصوير مباشر. */
  gallery?: boolean;
  /** photo وvideo: يُطلب فقط عند وجود خلل في بقية الإجابات. */
  onlyIssue?: boolean;
}

export interface TaskFileInfo { id: string; field: string; video: boolean; repeated: boolean; takenAt: string | null; at: string; by: string; /** false: انتهت مدة الحفظ. */ kept: boolean }

/** list: المختار من البنود، أو نتيجة كل بند بالترتيب (ok أو bad) في inspect. */
export interface FieldValue { text?: string | null; list?: string[] | null; reason?: string | null }
export type FieldValues = Record<string, FieldValue>;

export interface DailyTask {
  /** null: مهمة يوم قادم، عرض فقط. */
  id: string | null;
  title: string;
  details: string | null;
  section: string | null;
  link?: "inventory" | null;
  priority: number;
  weight: number;
  status: TaskStatus;
  dueKind: TimingKind;
  opensAt: string | null;
  dueAt: string | null;
  late: boolean;
  issue: boolean;
  locked: boolean;
  shared: boolean;
  employeeId: string | null;
  employeeName: string | null;
  branchId: string;
  branchName: string;
  templateId: string;
  finishedAt: string | null;
  doneBy: string | null;
  reason: string | null;
  canUndo: boolean;
  fields: TaskField[];
  values: FieldValues;
  version: number;
  workDate?: string;
  review?: ReviewState | null;
  reviewNote?: string | null;
  reviewedBy?: string | null;
  reviewedAt?: string | null;
  /** سُجلت بلا اتصال: وقت وصولها إلى الخادم. */
  sentAt?: string | null;
  files?: TaskFileInfo[];
  /** نُقلت إليه أو ينوب فيها عن هذا الموظف. */
  insteadOf?: string | null;
}

/** running: السجل شغّال لكن صاحب الحساب مستثنى منه، فلا مهام له، ومتابعة غيره تبقى. */
export interface MyTasks { enabled: boolean; running?: boolean; title: string; now: string; today: string; day: string; timeZone: string; undoMinutes: number; tasks: DailyTask[];
  /** دقائق التذكير قبل الموعد، وتكرار التنبيه. 0: بلا. */
  remind?: number;
  again?: number;
  /** طلب المسؤول تصحيح وردية كاملة ولم يُجب عنه بعد. */
  shift?: { day: string; note: string | null; by: string } | null;
}

export interface LeadAlerts { enabled: boolean; again: number; waiting: number; late: { id: string; title: string; name: string }[]; absent: string[] }
/** قرار المسؤول على ملخص وردية موظف. changed: تغيّرت الأرقام بعد الاعتماد. */
export interface ShiftReview { id: string; state: "Approved" | "Returned" | "Answered"; note: string | null; by: string; at: string; version: number; changed: boolean }

export interface TaskAct { action: "draft" | "done" | "unable" | "undo"; key: string; version: number; values?: FieldValues; reason?: string; agoSeconds?: number }
export interface TaskFileInput { key: string; field: string; data: string; thumb: string | null; takenAt: string }

export type DecisionKind = "approve" | "return" | "reject" | "exempt" | "unexempt" | "postpone" | "reassign";
export interface TaskDecision { action: DecisionKind; key: string; version: number; note?: string; employeeId?: string; time?: string }
export interface UrgentTask { key: string; title: string; details?: string; employeeId?: string; branchId?: string; time?: string; photo: boolean; high: boolean }

export interface Named { id: string; name: string }

/** null: «لا ينطبق»، لا صفر. الأعداد بالمهام، والنسب بالأوزان. */
export interface TaskRates {
  due: number; done: number; onTime: number; late: number; missed: number; waiting: number; returned: number; unable: number; exempt: number; issues: number; delivered: number; reviewed: number;
  completion: number | null; commitment: number | null; quality: number | null; coverage: number | null;
}
export interface ReportGroup { key: string; name: string; branch: string | null; rates: TaskRates }
export interface ReportRow {
  day: string; branch: string; employee: string | null; title: string; template: string | null; priority: number; weight: number; status: DailyTask["status"]; review: DailyTask["review"];
  late: boolean; issue: boolean; away: boolean; dueAt: string | null; finishedAt: string | null; doneBy: string | null; reason: string | null; reviewedBy: string | null; reviewNote: string | null;
}
export interface TaskReport {
  enabled: boolean; from: string; to: string; today: string; timeZone: string; maxDays: number; attendance: boolean;
  branches: Named[]; staff: Named[]; templates: Named[]; totals: TaskRates;
  /** مهام من لم يداوم: خارج الأرقام. */
  away: number;
  people: ReportGroup[]; tasks: ReportGroup[]; days: ReportGroup[]; rows: ReportRow[] | null;
}
export interface ReportFilter { from?: string; to?: string; branch?: string; employee?: string; priority?: string; template?: string }

export interface FollowedDay {
  enabled: boolean;
  now: string;
  today: string;
  day: string;
  timeZone: string;
  branches: Named[];
  /** من يمكن تكليفه. */
  staff: Named[];
  /** لم يسجلوا حضورهم ولم ينفذوا شيئاً: لا تُحسب مهامهم عليهم. */
  absent: string[];
  tasks: DailyTask[];
  /** من أنهى دوامه ووقت خروجه. */
  left?: { id: string; at: string }[];
  /** «دوامي» مفعّل. بدونه لا يُعرف من خرج، فيُراجع الملخص متى شاء المسؤول. */
  attendance?: boolean;
  /** انتهى يوم العمل. */
  ended?: boolean;
  shifts?: ShiftReview[];
}

export interface TaskEvent { id: number; action: string; by: string; at: string; before: string | null; after: string | null; files?: string[] }

export type RepeatKind = "daily" | "week" | "days" | "weeks" | "date";
export type TimingKind = "day" | "times" | "start" | "end";
export interface TaskRepeat { kind: RepeatKind; days?: number[] | null; every?: number | null; from?: string | null }
export interface TaskTiming { kind: TimingKind; times?: string[] | null; minutes?: number | null }
export interface TaskAudience { mode: "Each" | "Shared"; branches: string[]; employees: string[]; roles: string[]; groups: string[]; shift: "all" | "morning" | "evening" }
export interface TaskLine {
  key: string;
  section: string | null;
  title: string;
  details: string | null;
  priority: number;
  weight: number;
  hidden: boolean;
  repeat: TaskRepeat;
  timing: TaskTiming;
  grace: number;
  fields: TaskField[];
  review?: "none" | "all" | "issue" | "sample" | null;
  sample?: number;
  /** الشاشة التي تُنفَّذ منها المهمة: يظهر للموظف زر يفتحها. */
  link?: "inventory" | null;
}
export interface TaskSection { key: string; name: string }
export interface TaskDefinition { audience: TaskAudience; sections: TaskSection[]; tasks: TaskLine[] }

export interface TaskTemplate {
  id: string;
  name: string;
  state: "Active" | "Stopped" | "Archived";
  version: number;
  effectiveFrom: string;
  definition: TaskDefinition;
  updatedAt: string;
  updatedBy: string;
}

export interface TaskSettings { enabled: boolean; title: string; keepDays: number; remindMinutes: number; againMinutes: number; escalateMinutes: number; /** الموظف ← من ينوب عنه يوم إجازته. */ substitutes: Record<string, string> }

export interface TaskSetup {
  settings: TaskSettings;
  today: string;
  timeZone: string;
  /** «دوامي» مفعّل: الوردية والغياب معروفان. */
  attendance: boolean;
  eveningStart: string;
  templates: TaskTemplate[];
  branches: Named[];
  employees: Named[];
  /** المستثنون من السجل كله. */
  excluded?: string[];
  /** من يشمله نموذج فعّال لولا الاستثناء. */
  covered?: string[];
  roles: Named[];
  groups: Named[];
  warnings: string[];
  saved: string | null;
}

export interface TaskPreview {
  day: string;
  timeZone: string;
  people: { id: string; name: string | null; branch: string; tasks: { title: string; dueKind: TimingKind; opensAt: string | null; dueAt: string | null }[] }[];
  waitsForShift: boolean;
  warnings: string[];
}

export interface TemplateDraft { id: string | null; name: string; version: number; definition: TaskDefinition }

export class DailyTaskError extends Error {
  /** 0: لم يصل رد من الخادم. */
  readonly status: number;

  constructor(message: string, status: number) {
    super(message);
    this.status = status;
  }
}

/** حروف base64 في الجزء: من مضاعفات 4 حتى يُجمع النص كما هو، والطلب كله دون 1 ميغابايت. نفس حد الخادم (MaxPartChars). */
export const FILE_PART_CHARS = 600_000;
export function fileParts(data: string, size = FILE_PART_CHARS): string[] {
  if (data.length <= size) return [data];
  const parts: string[] = [];
  for (let start = 0; start < data.length; start += size) parts.push(data.slice(start, start + size));
  return parts;
}

const OFFLINE_TEXT = "تعذر الاتصال. تحقق من الإنترنت.";

export function createDailyTasksClient(session: DeviceSession) {
  async function send(path: string, method = "GET", body?: unknown, background = false): Promise<Response> {
    let response: Response;
    try {
      response = await fetch(`/api/daily-tasks${path}`, {
        method,
        headers: { ...deviceHeaders(session), ...(body === undefined ? {} : { "Content-Type": "application/json" }), ...(background ? { "X-XtraPOS-Background": "1" } : {}) },
        body: body === undefined ? undefined : JSON.stringify(body),
      });
    } catch {
      throw new DailyTaskError(OFFLINE_TEXT, 0);
    }
    if (response.ok) return response;
    if (response.status === 401) throw new DailyTaskError("انتهت الجلسة. سجّل الدخول مرة أخرى.", 401);
    // يرفضه الخادم قبل أن يصل البرنامج، فلا رسالة منه.
    if (response.status === 413) throw new DailyTaskError("الملف أكبر مما يقبله الخادم. صوّر من جديد أو قصّر الفيديو.", 413);
    const failure = (await response.json().catch(() => null)) as { message?: string } | null;
    const unanswered = !failure?.message && response.status >= 502;
    throw new DailyTaskError(failure?.message?.trim() || (unanswered ? OFFLINE_TEXT : "تعذر تنفيذ الطلب."), unanswered ? 0 : response.status);
  }
  const call = async <T,>(...input: Parameters<typeof send>): Promise<T> => (await send(...input)).json() as Promise<T>;

  return {
    mine: (day?: string, background = false) => call<MyTasks>(`/mine${day ? `?day=${day}` : ""}`, "GET", undefined, background),
    act: (id: string, input: TaskAct) => call<MyTasks>(`/items/${id}`, "POST", input, true),
    // في الخلفية: شبكة معلقة تُقطع بعد ثوانٍ فتبقى الحركة على الجهاز، وإعادتها بالمعرّف نفسه آمنة.
    // خادم الويب يرفض الطلب فوق 1 ميغابايت: الملف الكبير (الفيديو) يُرسل أجزاء بالترتيب، وإعادة جزء بالمعرّف نفسه آمنة.
    async upload(id: string, file: TaskFileInput): Promise<{ id: string }> {
      const parts = fileParts(file.data);
      if (parts.length === 1) return call<{ id: string }>(`/items/${id}/files`, "POST", file, true);
      let reply = { id: file.key };
      for (const [part, data] of parts.entries()) {
        reply = await call<{ id: string }>(`/items/${id}/files`, "POST", { ...file, data, thumb: part === parts.length - 1 ? file.thumb : null, part, parts: parts.length }, true);
      }
      return reply;
    },
    file: async (id: string, thumb: boolean, manage = false) => (await send(`${manage ? "/manage" : ""}/files/${id}${thumb ? "?thumb=true" : ""}`, "GET", undefined, true)).blob(),
    decide: (id: string, decision: TaskDecision) => call<FollowedDay>(`/manage/items/${id}`, "POST", decision),
    alerts: () => call<LeadAlerts>("/manage/alerts", "GET", undefined, true),
    absent: (input: { key: string; fromId: string; toId?: string; note?: string }) => call<FollowedDay>("/manage/absent", "POST", input),
    reviewShift: (input: { key: string; employeeId: string; day: string; action: "approve" | "return"; version: number; note?: string }) => call<FollowedDay>("/manage/shift", "POST", input),
    answerShift: (input: { key: string; day: string }) => call<MyTasks>("/shift", "POST", input),
    urgent: (task: UrgentTask) => call<FollowedDay>("/manage/urgent", "POST", task),
    day: (day?: string) => call<FollowedDay>(`/manage/day${day ? `?day=${day}` : ""}`),
    report: (filter: ReportFilter, detail = false) => {
      const query = new URLSearchParams(Object.entries({ ...filter, ...(detail ? { detail: "true" } : {}) }).filter((entry): entry is [string, string] => !!entry[1]));
      return call<TaskReport>(`/manage/report${query.size ? `?${query}` : ""}`);
    },
    events: (id: string) => call<{ events: TaskEvent[] }>(`/manage/items/${id}/events`),
    setup: () => call<TaskSetup>("/manage/setup"),
    saveSettings: (settings: TaskSettings) => call<TaskSetup>("/manage/settings", "PUT", settings),
    exclude: (employeeId: string, excluded: boolean) => call<TaskSetup>("/manage/excluded", "POST", { employeeId, excluded }),
    saveTemplate: (draft: TemplateDraft, tomorrow: boolean) => call<TaskSetup>("/manage/templates", "PUT", { ...draft, tomorrow }),
    setState: (id: string, state: TaskTemplate["state"]) => call<TaskSetup>(`/manage/templates/${id}/state`, "POST", { state }),
    preview: (draft: TemplateDraft, date: string) => call<TaskPreview>("/manage/preview", "POST", { id: draft.id, name: draft.name, definition: draft.definition, date }),
  };
}

export type DailyTasksClient = ReturnType<typeof createDailyTasksClient>;
