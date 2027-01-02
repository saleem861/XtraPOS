import type { DeviceSession } from "../types/setup";
import type { PasskeyOptions, PunchPasskey } from "./attendance";
import { deviceHeaders } from "./client";

export interface JaafarSpending {
  capUsd: number;
  spentUsd: number;
  level: "ok" | "warning" | "stopped";
}

export interface JaafarStatus {
  configured: boolean;
  keyHint: string;
  spending: JaafarSpending;
  running: { turnId: string; conversationId: string } | null;
  /** موظف سمح له المدير: spending رصيده هو، ولا إعدادات له. */
  staff: boolean;
  /** سبب توقفه عند الموظف (رصيد أو مدة)، أو null. */
  blocked: string | null;
  endsOn: string | null;
  canCommand: boolean;
  /** يقرأ كل بيانات المحلات، لا فرعه وحده. */
  fullData: boolean;
  /** طلبات موظفين تنتظر مدير النظام. */
  waiting: number;
  /** توجد خطة شراء وله أن يراها. */
  plan?: boolean;
}

export interface JaafarPlanDay {
  date: string;
  opening: number;
  due: number;
  purchases: number;
  /** ما يُتوقع أن يدخل السيولة بعد اليوم. */
  income: number;
  /** مبيعات اليوم المتوقعة كلها، أو null إن لم تُحدد. */
  target: number | null;
  closing: number;
  /** المبيعات الفعلية، أو null ليوم لم يأت. */
  sales: number | null;
  /** paid: ما دُفع فعلاً، أو null إن كان لا يُتابع. */
  dues: { label: string; amount: number; paid: number | null }[];
}

export interface JaafarPlanOrder {
  date: string;
  supplier: string;
  amount: number;
  lines: { item: string; number: string | null; quantity: number; unit: string; amount: number; stock: number | null; dailySales: number | null }[];
}

export interface JaafarPlan {
  title: string;
  notes: string | null;
  from: string;
  to: string;
  today: string;
  updatedAt: string;
  days: JaafarPlanDay[];
  orders: JaafarPlanOrder[];
  /** invoiced و paid منذ أول يوم في الخطة، أو null إن كان لا يُتابع. */
  suppliers: { supplier: string; planned: number; invoiced: number | null; paid: number | null }[];
}

/** off: مطفي، waiting: لم تبدأ مدته، expired: انتهت، spent: خلص رصيد الشهر. */
export type JaafarStaffState = "off" | "waiting" | "active" | "expired" | "spent";

export interface JaafarGrant {
  enabled: boolean;
  limitUsd: number;
  startsOn: string;
  /** آخر يوم، أو null = مفتوحة. */
  endsOn: string | null;
  canCommand: boolean;
  /** يُجاب عن كل الفروع والموظفين والتكلفة والأرباح والرواتب. */
  fullData: boolean;
}

export interface JaafarStaffMember extends Omit<JaafarGrant, "limitUsd" | "startsOn"> {
  userId: string;
  name: string;
  branches: string;
  limitUsd: number | null;
  startsOn: string | null;
  spentUsd: number;
  state: JaafarStaffState;
}

export interface JaafarStaffList {
  today: string;
  staff: JaafarStaffMember[];
}

export interface JaafarConversation {
  id: string;
  title: string;
  updatedAt: string;
}

export interface JaafarMessage {
  id: number;
  author: "user" | "jaafar";
  body: string;
  createdAt: string;
}

export interface JaafarMemory {
  id: number;
  body: string;
  createdAt: string;
}

export type JaafarCommandStatus = "Pending" | "Running" | "Done" | "Failed" | "Cancelled" | "Undoing" | "Undone" | "Expired" | "Unknown";

/** أمر ينتظر الموافقة أو قُرِّر فيه: بطاقة «قبل وبعد». */
export interface JaafarCommand {
  id: string;
  conversationId: string;
  messageId: number | null;
  title: string;
  rows: { label: string; before: string | null; after: string }[];
  note: string | null;
  needsProof: boolean;
  status: JaafarCommandStatus;
  canUndo: boolean;
  result: string | null;
  createdAt: string;
  /** الموظف الذي طلبه، أو null لأمر المدير نفسه. */
  requestedBy?: string | null;
}

/** ما حصل للأمر. ok = false مع البطاقة كما هي الآن: لم يُنفَّذ، والسبب في message. */
export interface JaafarDecision {
  ok: boolean;
  message: string;
  command: JaafarCommand;
}

/** إثبات أوامر المال: بصمة الهاتف أو كلمة المرور. */
export interface JaafarProof {
  passkey?: PunchPasskey;
  password?: string;
}

export interface JaafarTurn {
  done: boolean;
  step: string;
  message: JaafarMessage | null;
  commands: JaafarCommand[];
  error: string | null;
}

export class JaafarError extends Error {
  readonly status: number;

  constructor(message: string, status: number) {
    super(message);
    this.status = status;
  }
}

async function call<T>(session: DeviceSession, method: string, path: string, body?: unknown): Promise<T> {
  let response: Response;
  try {
    response = await fetch(`/api/ai/${path}`, {
      method,
      headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch {
    throw new JaafarError("لا يوجد اتصال بالإنترنت.", 0);
  }
  if (response.status === 204) return undefined as T;
  const payload = await response.json().catch(() => ({})) as T & { message?: unknown };
  if (!response.ok) throw new JaafarError(typeof payload.message === "string" ? payload.message : "تعذر الاتصال بجعفر.", response.status);
  return payload;
}

/** طلبات شاشة «جعفر»: مدير النظام، ومن سمح له من الموظفين. */
export function jaafarApi(session: DeviceSession) {
  return {
    mine: () => call<{ allowed: boolean; waiting: number }>(session, "GET", "jaafar/mine"),
    staff: () => call<JaafarStaffList>(session, "GET", "jaafar/staff"),
    saveStaff: (userId: string, grant: JaafarGrant) => call<JaafarStaffList>(session, "PUT", `jaafar/staff/${userId}`, grant),
    plan: () => call<JaafarPlan>(session, "GET", "jaafar/plan"),
    status: () => call<JaafarStatus>(session, "GET", "jaafar/status"),
    conversations: async () => (await call<{ conversations: JaafarConversation[] }>(session, "GET", "jaafar/conversations")).conversations,
    messages: (id: string) => call<{ messages: JaafarMessage[]; commands: JaafarCommand[] }>(session, "GET", `jaafar/conversations/${id}`),
    deleteConversation: (id: string) => call<void>(session, "DELETE", `jaafar/conversations/${id}`),
    memories: async () => (await call<{ memories: JaafarMemory[] }>(session, "GET", "jaafar/memories")).memories,
    deleteMemory: (id: number) => call<void>(session, "DELETE", `jaafar/memories/${id}`),
    send: (conversationId: string | null, text: string) =>
      call<{ conversationId: string; turnId: string }>(session, "POST", "jaafar/messages", { conversationId, text }),
    retry: (conversationId: string) =>
      call<{ conversationId: string; turnId: string }>(session, "POST", "jaafar/messages", { conversationId, retry: true }),
    turn: (id: string) => call<JaafarTurn>(session, "GET", `jaafar/turns/${id}`),
    commandLog: async () => (await call<{ commands: JaafarCommand[] }>(session, "GET", "jaafar/commands")).commands,
    proof: () => call<PasskeyOptions>(session, "POST", "jaafar/commands/proof"),
    decide: (id: string, action: "confirm" | "cancel" | "undo", proof: JaafarProof = {}) =>
      call<JaafarDecision>(session, "POST", `jaafar/commands/${id}/${action}`, proof),
    saveCap: async (capUsd: number) => (await call<{ spending: JaafarSpending }>(session, "PUT", "jaafar/cap", { capUsd })).spending,
    saveKey: (apiKey: string) => call<{ keyHint: string }>(session, "PUT", "settings", { apiKey }),
  };
}
