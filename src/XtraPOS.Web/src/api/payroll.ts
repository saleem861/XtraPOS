import type { DeviceSession } from "../types/setup";
import type { PasskeyOptions, PunchPasskey } from "./attendance";
import { deviceHeaders, SetupClientError } from "./client";

export type PayKind = "Monthly" | "Hourly" | "Daily" | "None";
export type PaymentKind = "Wage" | "Advance" | "Bonus" | "Overtime" | "Repay";
export type PaymentStatus = "Pending" | "Confirmed" | "Reversed";
export type AckStatus = "None" | "Pending" | "Signed" | "Declined" | "Objection" | "Paper" | "Cancelled";

export type AllowanceUnit = "Fixed" | "Percent" | "Yearly";
export interface AllowanceType { label: string; amount: number; unit: AllowanceUnit | null }
/** days: رصيد السنة. null = بلا حد. */
export interface LeaveType { label: string; paid: boolean; days: number | null }

export interface PayrollSettings {
  startDate: string | null;
  bank: boolean;
  partialPay: boolean;
  passkey: boolean;
  employeeAccount: boolean;
  advances: boolean;
  monthBasis: "Calendar" | "Thirty";
  allowances: boolean;
  leaves: boolean;
  overtime: boolean;
  overtimeAfterHours: number;
  overtimeFactor: number;
  overtimeMinMinutes: number;
  overtimeMaxHours: number;
  overtimeTypes: string[];
  absenceCut: boolean;
  restDays: number;
  absenceFactor: number;
  lateCut: boolean;
  lateGrace: number;
  lateWhole: boolean;
  lateFactor: number;
  exempt: string[];
  allowanceTypes: AllowanceType[];
  leaveTypes: LeaveType[];
  effectiveFrom: string | null;
}

/** الخصم وقسط السلفة بالسالب. open: الباقي على البند أو السلفة قبل هذه القسيمة. date: يوم الغياب أو التأخير. */
export interface PayrollLine { kind: string; label: string; quantity: number | null; rate: number | null; amount: number; sourceId: string | null; open: number | null; date?: string | null }

export interface PayrollDraft { from: string; to: string; gross: number; deductions: number; net: number; hours: number; lines: PayrollLine[]; due: boolean; ready: boolean }

export interface PayrollPerson {
  id: string;
  name: string;
  number: string | null;
  active: boolean;
  payType: PayKind | null;
  rate: number | null;
  cycle: string | null;
  draft: PayrollDraft;
  problems: string[];
  unpaid: number;
  advances: number;
}

export interface PayrollCurrent {
  today: string;
  through: string;
  startDate: string | null;
  started: boolean;
  settings: PayrollSettings;
  me: string;
  people: PayrollPerson[];
  totals: { unapproved: number; unpaid: number; paidThisMonth: number; unsigned: number; objections: number; proposed: number; pending: number; exceptions: number };
}

export interface PayrollSlip {
  id: string; number: number; cycle: string; from: string; to: string; gross: number; deductions: number; net: number; paid: number;
  status: "Approved" | "Cancelled"; approvedAt: string; approvedBy: string; documentId: string | null; cancelReason: string | null;
}

export interface PayrollPayment {
  id: string; number: number; employeeId: string; employeeName: string; kind: PaymentKind; method: "Cash" | "Bank"; amount: number; status: PaymentStatus; at: string; by: string;
  branch: string | null; reference: string | null; note: string | null; reversedAt: string | null; reversedBy: string | null; reverseReason: string | null; documentId: string | null; ack: AckStatus | null; ackAt: string | null;
}

export interface PayrollItem {
  id: string; employeeId: string; employeeName: string; kind: string; label: string; adds: boolean; amount: number; remaining: number; date: string; note: string | null;
  status: "Proposed" | "Approved"; source: string; createdAt: string; createdBy: string;
}

export interface PayrollAdvance { id: string; employeeId: string; employeeName: string; amount: number; remaining: number; givenOn: string; installment: number | null; repayFrom: string; opening: boolean; note: string | null }

export interface StaffJob { startDate: string | null; fixedDate: string | null; endDate: string | null; jobTitle: string | null; bankName: string | null; bankAccount: string | null; leaveDays?: number | null }

export interface PayrollAccount {
  today: string;
  through: string;
  startDate: string | null;
  started: boolean;
  timeZone: string;
  settings: PayrollSettings;
  person: PayrollPerson;
  job: StaffJob;
  slips: PayrollSlip[];
  payments: PayrollPayment[];
  items: PayrollItem[];
  advances: PayrollAdvance[];
  objections: { id: string; documentId: string | null; note: string; at: string; reply: string | null; repliedAt: string | null; repliedBy: string | null }[];
  allowances: { id: string; label: string; amount: number; from: string; to: string | null; unit?: AllowanceUnit }[];
  leaves: { id: string; paid: boolean; from: string; to: string; hours: number | null; note: string | null; label?: string | null }[];
  leaveBalances?: LeaveBalance[];
  excuses?: { date: string; note: string | null; by: string }[];
  /** له سجلات منقولة من النظام القديم. */
  legacy?: boolean;
}

export interface LeaveBalance { label: string; days: number; used: number; left: number }

export interface LegacyRow { id: number; kind: "Salary" | "Allowance" | "Advance" | "Errors"; date: string; endDate: string | null; label: string; amount: number; basic: number | null; additions: number | null; deductions: number | null }

export interface PayrollContent {
  type: "Slip" | "Receipt";
  documentId: string;
  version: number;
  company: string;
  number: number;
  employeeId: string;
  employeeName: string;
  employeeNumber?: string;
  jobTitle?: string;
  issuedOn: string;
  issuedBy: string;
  currency: string;
  payType?: PayKind;
  rate?: number;
  cycle?: string;
  from?: string;
  to?: string;
  lines?: { kind: string; label: string; quantity?: number; rate?: number; amount: number }[];
  gross?: number;
  deductions?: number;
  net?: number;
  previousUnpaid?: number;
  advancesLeft?: number;
  kind?: PaymentKind;
  amount?: number;
  method?: "Cash" | "Bank";
  reference?: string;
  covers?: { slipNumber: number; from: string; to: string; amount: number; remaining: number }[];
  ackText?: string;
}

export interface PayrollDocument {
  id: string;
  content: PayrollContent;
  hash: string;
  intact: boolean;
  createdAt: string;
  timeZone: string;
  status: string;
  ack: AckStatus;
  ackAt: string | null;
  ackNote: string | null;
  ackBy: string | null;
  signature: { id: string; at: string } | null;
  payments: PayrollPayment[];
  mine: boolean;
}

export interface ArchiveRow {
  id: string; kind: "Slip" | "Receipt"; employeeId: string; employeeName: string; number: number; amount: number; status: string; ack: AckStatus; ackAt: string | null; at: string; by: string;
  paymentKind: PaymentKind | null; method: "Cash" | "Bank" | null; from: string | null; to: string | null; branch: string | null; paid: number;
}

export interface ArchiveFilter { from?: string; to?: string; employee?: string; kind?: string; ack?: string; number?: string }

export interface PayrollWaiting {
  timeZone: string;
  items: PayrollItem[];
  objections: { id: string; employeeId: string; employeeName: string; documentId: string | null; note: string; at: string }[];
  payments: PayrollPayment[];
  oldPayrollErrors: { id: string; employeeId: string; employeeName: string; amount: number; at: string; by: string | null; note: string | null }[];
}

export interface VerifyResult { intact: boolean; hash: string; signed: boolean; valid: boolean; failure: string | null; evidence: Record<string, unknown> | null }

export interface PayInput { key: string; employeeId: string; amount: number; method: "Cash" | "Bank"; kind: PaymentKind; reference?: string; note?: string; transferred?: boolean; installment?: number }

export interface MySummary { shown: boolean; pending: number; unpaid: number }

/** status = 0: لم يصل رد، فقد تكون العملية وصلت. إعادتها بالمفتاح نفسه لا تكررها. */
export class PayrollError extends SetupClientError {
  readonly status: number;
  constructor(message: string, status: number) {
    super(message);
    this.status = status;
  }
}

const OFFLINE = "الرواتب تحتاج الاتصال، ولم يصل رد من الخادم. أعد المحاولة، ولن تتكرر العملية.";

export function createPayrollClient(session: DeviceSession) {
  const headers = deviceHeaders(session);

  async function json<T>(path: string, method = "GET", body?: unknown): Promise<T> {
    let response: Response;
    try {
      response = await fetch(`/api/payroll${path}`, {
        method,
        headers: body === undefined ? headers : { ...headers, "Content-Type": "application/json" },
        body: body === undefined ? undefined : JSON.stringify(body),
      });
    } catch {
      throw new PayrollError(OFFLINE, 0);
    }
    if (response.ok) return response.json() as Promise<T>;
    if (response.status === 401) throw new PayrollError("انتهت الجلسة. سجّل الدخول مرة أخرى.", 401);
    const failure = (await response.json().catch(() => null)) as { message?: string } | null;
    const unanswered = !failure?.message && response.status >= 502;
    throw new PayrollError(failure?.message?.trim() || (unanswered ? OFFLINE : "تعذر تنفيذ الطلب."), unanswered ? 0 : response.status);
  }

  const query = (values: Record<string, string | undefined>) => {
    const text = new URLSearchParams(Object.entries(values).filter((entry): entry is [string, string] => !!entry[1])).toString();
    return text ? `?${text}` : "";
  };
  type Done = { message: string };
  return {
    summary: () => json<MySummary>("/mine/summary"),
    mine: () => json<PayrollAccount>("/mine"),
    myDocument: (id: string) => json<PayrollDocument>(`/mine/documents/${id}`),
    challenge: (id: string) => json<PasskeyOptions>(`/mine/documents/${id}/challenge`, "POST"),
    sign: (id: string, passkey: PunchPasskey) => json<PayrollDocument>(`/mine/documents/${id}/sign`, "POST", passkey),
    respond: (id: string | null, action: "decline" | "objection", note: string) => json<Done>(id ? `/mine/documents/${id}/respond` : "/mine/objections", "POST", { action, note }),
    openLink: (token: string) => json<{ documentId: string }>("/mine/link", "POST", { token }),

    current: (through?: string) => json<PayrollCurrent>(`/manage/current${query({ through })}`),
    waiting: () => json<PayrollWaiting>("/manage/waiting"),
    account: (id: string) => json<PayrollAccount>(`/manage/employees/${id}`),
    preview: (employeeId: string, through: string, chosen: Record<string, number>) => json<PayrollAccount>("/manage/preview", "POST", { employeeId, through, chosen }),
    approve: (input: { key: string; employeeId: string; through: string; net: number; chosen?: Record<string, number> }) => json<{ slipId: string; number: number }>("/manage/approve", "POST", input),
    cancelSlip: (id: string, reason: string) => json<Done>(`/manage/slips/${id}/cancel`, "POST", { reason }),
    pay: (input: PayInput) => json<{ payment: PayrollPayment; warning: string | null }>("/manage/pay", "POST", input),
    confirm: (id: string, reference: string) => json<{ payment: PayrollPayment }>(`/manage/payments/${id}/confirm`, "POST", { reference }),
    reverse: (id: string, reason: string) => json<{ payment: PayrollPayment; warning: string | null }>(`/manage/payments/${id}/reverse`, "POST", { reason }),
    addItem: (input: { key: string; employeeId: string; kind: string; amount: number; date?: string; note?: string }) => json<{ status: string }>("/manage/items", "POST", input),
    decideItem: (id: string, approve: boolean, note?: string) => json<Done>(`/manage/items/${id}/decide`, "POST", { approve, note }),
    openingAdvance: (input: { key: string; employeeId: string; amount: number; installment?: number; note?: string }) => json<unknown>("/manage/advances/opening", "POST", input),
    planAdvance: (id: string, input: { installment: number | null; repayFrom: string }) => json<Done>(`/manage/advances/${id}`, "PUT", input),
    repayAdvance: (id: string, input: { key: string; amount: number; note?: string }) => json<Done>(`/manage/advances/${id}/repay`, "POST", input),
    jobs: () => json<{ jobs: (StaffJob & { employeeId: string })[] }>("/manage/jobs"),
    saveJob: (id: string, job: StaffJob) => json<Done>(`/manage/jobs/${id}`, "PUT", job),
    addAllowance: (input: { employeeId: string; label: string; amount: number; unit: AllowanceUnit; from: string }) => json<unknown>("/manage/allowances", "POST", input),
    endAllowance: (id: string, to: string) => json<Done>(`/manage/allowances/${id}/end`, "POST", { to }),
    addLeave: (input: { employeeId: string; paid: boolean; from: string; to: string; hoursPerDay?: number; note?: string; label?: string }) => json<unknown>("/manage/leaves", "POST", input),
    cancelLeave: (id: string) => json<Done>(`/manage/leaves/${id}/cancel`, "POST"),
    excuse: (employeeId: string, date: string, note: string, remove = false) => json<Done>("/manage/excuses", "POST", { employeeId, date, note: note || undefined, remove }),
    legacy: (id: string) => json<{ rows: LegacyRow[] }>(`/manage/employees/${id}/legacy`),
    settings: () => json<{ settings: PayrollSettings; scheduled: boolean; dayOff: boolean; today: string; timeZone: string; versions: { version: number; at: string; by: string }[] }>("/manage/settings"),
    saveSettings: (settings: PayrollSettings) => json<{ settings: PayrollSettings }>("/manage/settings", "PUT", settings),
    archive: (filter: ArchiveFilter) => json<{ today: string; timeZone: string; rows: ArchiveRow[] }>(`/manage/documents${query({ ...filter })}`),
    document: (id: string) => json<PayrollDocument>(`/manage/documents/${id}`),
    link: (id: string) => json<{ url: string; minutes: number }>(`/manage/documents/${id}/link`, "POST"),
    paper: (id: string, reason: string) => json<PayrollDocument>(`/manage/documents/${id}/paper`, "POST", { reason }),
    verify: (id: string) => json<VerifyResult>(`/manage/documents/${id}/verify`, "POST"),
    reply: (id: string, reason: string) => json<Done>(`/manage/objections/${id}/reply`, "POST", { reason }),
    log: (before?: number) => json<{ timeZone: string; rows: { id: number; action: string; details: string | null; by: string; at: string; employeeName: string | null }[] }>(`/manage/log${query({ before: before ? String(before) : undefined })}`),
  };
}

export type PayrollClient = ReturnType<typeof createPayrollClient>;
