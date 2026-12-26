import type { DeviceSession } from "../types/setup";
import { deviceHeaders } from "./client";

export type TaskStatus = "Pending" | "Draft" | "Done" | "Unable";
export type FieldKind = "confirm" | "match" | "choice" | "multi" | "checklist" | "inspect" | "number" | "percent" | "text" | "long" | "list" | "date" | "time";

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
}

/** list: المختار من البنود، أو نتيجة كل بند بالترتيب (ok أو bad) في inspect. */
export interface FieldValue { text?: string | null; list?: string[] | null; reason?: string | null }
export type FieldValues = Record<string, FieldValue>;

export interface DailyTask {
  /** null: مهمة يوم قادم، عرض فقط. */
  id: string | null;
  title: string;
  details: string | null;
  section: string | null;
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
}

export interface MyTasks { enabled: boolean; title: string; now: string; today: string; day: string; timeZone: string; undoMinutes: number; tasks: DailyTask[] }

export interface TaskAct { action: "draft" | "done" | "unable" | "undo"; key: string; version: number; values?: FieldValues; reason?: string }

export interface Named { id: string; name: string }

export interface FollowedDay {
  enabled: boolean;
  now: string;
  today: string;
  day: string;
  timeZone: string;
  branches: Named[];
  /** لم يسجلوا حضورهم ولم ينفذوا شيئاً: لا تُحسب مهامهم عليهم. */
  absent: string[];
  tasks: DailyTask[];
}

export interface TaskEvent { id: number; action: string; by: string; at: string; before: string | null; after: string | null }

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

export interface TaskSetup {
  settings: { enabled: boolean; title: string };
  today: string;
  timeZone: string;
  /** «دوامي» مفعّل: الوردية والغياب معروفان. */
  attendance: boolean;
  eveningStart: string;
  templates: TaskTemplate[];
  branches: Named[];
  employees: Named[];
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

const OFFLINE_TEXT = "تعذر الاتصال. تحقق من الإنترنت.";

export function createDailyTasksClient(session: DeviceSession) {
  async function call<T>(path: string, method = "GET", body?: unknown, background = false): Promise<T> {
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
    if (response.ok) return response.json() as Promise<T>;
    if (response.status === 401) throw new DailyTaskError("انتهت الجلسة. سجّل الدخول مرة أخرى.", 401);
    const failure = (await response.json().catch(() => null)) as { message?: string } | null;
    const unanswered = !failure?.message && response.status >= 502;
    throw new DailyTaskError(failure?.message?.trim() || (unanswered ? OFFLINE_TEXT : "تعذر تنفيذ الطلب."), unanswered ? 0 : response.status);
  }

  return {
    mine: (day?: string, background = false) => call<MyTasks>(`/mine${day ? `?day=${day}` : ""}`, "GET", undefined, background),
    act: (id: string, input: TaskAct) => call<MyTasks>(`/items/${id}`, "POST", input),
    day: (day?: string) => call<FollowedDay>(`/manage/day${day ? `?day=${day}` : ""}`),
    events: (id: string) => call<{ events: TaskEvent[] }>(`/manage/items/${id}/events`),
    setup: () => call<TaskSetup>("/manage/setup"),
    saveSettings: (settings: { enabled: boolean; title: string }) => call<TaskSetup>("/manage/settings", "PUT", settings),
    saveTemplate: (draft: TemplateDraft, tomorrow: boolean) => call<TaskSetup>("/manage/templates", "PUT", { ...draft, tomorrow }),
    setState: (id: string, state: TaskTemplate["state"]) => call<TaskSetup>(`/manage/templates/${id}/state`, "POST", { state }),
    preview: (draft: TemplateDraft, date: string) => call<TaskPreview>("/manage/preview", "POST", { id: draft.id, name: draft.name, definition: draft.definition, date }),
  };
}

export type DailyTasksClient = ReturnType<typeof createDailyTasksClient>;
