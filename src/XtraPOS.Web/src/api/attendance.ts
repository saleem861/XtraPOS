import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

/** Unapproved: انتهى الدوام ووقت حضوره (من طلب) ينتظر الموافقة. */
export type PeriodState = "Completed" | "Working" | "Incomplete" | "Estimated" | "Unapproved";
export type RequestKind = "In" | "Out" | "Both" | "Fix";
export type RequestStatus = "Pending" | "Approved" | "Rejected" | "Cancelled";

/** فترة دوام. الأوقات UTC من الخادم، وworkDate يوم الحضور بتوقيت المحل (yyyy-mm-dd). */
export interface AttendancePeriod {
  id: string;
  employeeId: string;
  employeeName: string;
  branchId: string;
  branchName: string;
  workDate: string;
  inAt: string;
  outAt: string | null;
  inSource: string;
  outSource: string | null;
  originalIn: string | null;
  originalOut: string | null;
  needsReview: boolean;
  state: PeriodState;
  /** null للناقصة: لا تُعرض صفراً. */
  minutes: number | null;
  /** الاستراحات المنتهية، ولا تُنقص من المدة. */
  breakMinutes?: number;
  /** بداية استراحة جارية. */
  breakSince?: string | null;
}

export interface AttendanceRequest {
  id: string;
  employeeId: string;
  employeeName: string;
  branchId: string;
  branchName: string;
  attendanceId: string | null;
  kind: RequestKind;
  workDate: string;
  oldIn: string | null;
  oldOut: string | null;
  newIn: string | null;
  newOut: string | null;
  reason: string | null;
  status: RequestStatus;
  createdAt: string;
  decidedAt: string | null;
  decidedByName: string | null;
  decisionNote: string | null;
  seenAt: string | null;
  hasEvidence?: boolean;
  /** وافق المشرف وينتظر المدير. */
  firstApprovedByName?: string | null;
}

export interface AttendanceSummary {
  workDays: number;
  completedMinutes: number;
  averageMinutes: number | null;
  runningMinutes: number;
  incomplete: number;
  forgotten: number;
  corrected: number;
}

/** نتيجة يوم عمل، بالدقائق. open: في اليوم ما يمنع النتيجة النهائية. */
export interface AttendanceDay {
  employeeId: string;
  employeeName: string;
  branchId: string | null;
  date: string;
  required: number | null;
  actual: number | null;
  late: number;
  early: number;
  overtime: number;
  shortage: number;
  absent: boolean;
  off: boolean;
  open: boolean;
}

export interface SettingValue { on: boolean; value: string | null }
export type SettingValues = Record<string, SettingValue>;
export interface SettingDefinition {
  key: string;
  section: string;
  label: string;
  default: boolean;
  valueKind: "number" | "hours" | "date" | "time" | "week" | "days" | "dates" | "branch" | "employees" | "devices" | "ips" | null;
  valueLabel: string | null;
  defaultValue: string | null;
  min: number;
  max: number;
  /** عام فقط، لا يُخصص. */
  general: boolean;
  /** لا يعمل إلا مع أحد هذه. */
  needs: string[] | null;
  /** سطر يوضح أثره. */
  hint?: string | null;
}

export type SettingScope = "General" | "Branch" | "Group" | "Employee";
export interface AttendanceLevel { key: string; title: string; description: string; values: SettingValues }
export interface AttendanceGroup { id: string; name: string; priority: number; custom: boolean; members: string[] }
export interface AttendanceSettings {
  canEdit: boolean;
  /** المدير: كل النطاقات والمجموعات. */
  canEditAll: boolean;
  today: string;
  scope: SettingScope;
  id: string | null;
  definitions: SettingDefinition[];
  levels: AttendanceLevel[];
  /** للعامة كل القيم، ولغيرها ما حُدد في هذا النطاق فقط. */
  values: SettingValues;
  inherited: SettingValues;
  branches: { id: string; name: string; custom: boolean; hasLocation?: boolean; latitude?: number | null; longitude?: number | null }[];
  devices?: { id: string; name: string; branchId: string }[];
  groups: AttendanceGroup[];
  employees: { id: string; name: string; custom: boolean }[];
}

export interface MyAttendance {
  enabled: boolean;
  settings: SettingValues;
  timeZone: string;
  now: string;
  today: string;
  from: string;
  to: string;
  state: "none" | "working" | "done";
  current: AttendancePeriod | null;
  finished: AttendancePeriod[];
  /** دوام سابق بلا انصراف لم يُبتّ فيه. */
  previous: AttendancePeriod | null;
  periods: AttendancePeriod[];
  requests: AttendanceRequest[];
  days: AttendanceDay[];
  unseen: number;
  summary: AttendanceSummary;
  /** ما يلي للخيارات المتقدمة، ويغيب من خادم أقدم. */
  branchId?: string;
  /** في رد التسجيل فقط: سُجّل وهو خارج نطاق الفرع بهذه المسافة. */
  outsideMeters?: number | null;
  /** فروعه المصرح بها عند «تحديد الفرع يدوياً». */
  branches?: { id: string; name: string }[];
  hasPin?: boolean;
  /** مسؤول بديل للموافقة على الطلبات. */
  approver?: boolean;
  shift?: { startAt: string; endAt: string } | null;
  lastMonth?: { month: string; summary: AttendanceSummary } | null;
}

/** ما جُمع لحظة التسجيل. methods: qr وnetwork وdevice وlocation وpin وphoto وfingerprint. */
export interface AttendanceCheck {
  id: string;
  attendanceId: string;
  employeeId: string;
  side: "In" | "Out";
  at: string;
  methods: string;
  outside: boolean;
  distance: number | null;
  address: string | null;
  deviceInfo: string | null;
  hasPhoto: boolean;
}

/** الدوام مقابل أول وآخر بيع. الفرق بالدقائق، وnull لما لا يُقارن. */
export interface AttendanceComparison {
  employeeId: string;
  employeeName: string;
  branchId: string;
  date: string;
  inAt: string;
  firstSale: string | null;
  firstGap: number | null;
  firstFar: boolean;
  outAt: string | null;
  lastSale: string | null;
  lastGap: number | null;
  lastFar: boolean;
  sales: number;
}

export interface AttendanceAlerts {
  alerts: { key: string; label: string; count: number; names: string[] }[];
  summary: { present: number; working: number; finished: number; pending: number } | null;
}

export interface AttendanceEmployee { id: string; name: string; number: string | null; branchId: string | null }

export interface ManagedAttendance {
  now: string;
  today: string;
  from: string;
  to: string;
  timeZone: string;
  /** المدير: كل الفروع. */
  all: boolean;
  selfId: string;
  canManual: boolean;
  settings: SettingValues;
  branches: { id: string; name: string }[];
  employees: AttendanceEmployee[];
  periods: AttendancePeriod[];
  /** الجارية الآن والناقصة، مهما كانت الفترة المعروضة. */
  working: AttendancePeriod[];
  incomplete: AttendancePeriod[];
  requests: AttendanceRequest[];
  forgotThisMonth: { employeeId: string; count: number }[];
  /** سجّلوا خلال الفترة في فرع خارج نطاق المشرف. */
  elsewhere: string[];
  days: AttendanceDay[];
  /** ما يُحتسب فعلاً في هذه الفترة: late وearlyLeave وovertime وshortage وabsence. */
  uses: string[];
  checks?: AttendanceCheck[];
  comparisons?: AttendanceComparison[];
  /** مسؤول بديل: الطلبات وحدها. */
  onlyRequests?: boolean;
}

export interface AttendanceLogEntry {
  id: number;
  employeeId: string;
  employeeName: string;
  branchId: string;
  workDate: string;
  action: "Create" | "Update" | "Void";
  source: string;
  oldIn: string | null;
  oldOut: string | null;
  newIn: string | null;
  newOut: string | null;
  reason: string | null;
  actorName: string;
  createdAt: string;
}

/** توقيع بصمة الهاتف (WebAuthn) لتأكيد الحركة. */
export interface PunchPasskey { challenge: string; credentialId: string; clientDataJSON: string; authenticatorData: string; signature: string }
export interface PasskeyOptions {
  /** هاتف مربوط يمكن تأكيد حركاته بالبصمة. */
  available: boolean;
  /** للموظف بصمة مفعّلة على هذا الهاتف. */
  enabled: boolean;
  challenge?: string;
  rpId?: string;
  credentials?: string[];
}

export interface PunchProof {
  branchId?: string;
  latitude?: number;
  longitude?: number;
  accuracy?: number;
  qr?: string;
  /** JPEG بترميز base64. */
  photo?: string;
  pin?: string;
  newPin?: string;
  deviceInfo?: string;
}

export interface PunchInput {
  action: "in" | "out" | "break" | "resume";
  key: string;
  previous?: "setOut" | "stillWorking" | "review";
  previousOutDate?: string;
  previousOutTime?: string;
  passkey?: PunchPasskey;
  proof?: PunchProof;
  /** سُحبت دون اتصال قبل هذا العدد من الثواني. */
  agoSeconds?: number;
  auto?: boolean;
}

export interface CorrectionInput {
  kind: RequestKind;
  attendanceId?: string;
  date?: string;
  inTime?: string;
  outTime?: string;
  reason?: string;
  /** صورة الإثبات، JPEG بترميز base64. */
  evidence?: string;
}

export interface ManualInput {
  attendanceId?: string;
  employeeId?: string;
  branchId?: string;
  date?: string;
  inTime?: string;
  outTime?: string;
  reason: string;
}

export interface DecisionInput { action: "approve" | "reject"; date?: string; inTime?: string; outTime?: string; note?: string }

/** status = 0: لم يصل رد من الخادم، فقد تكون العملية وصلت أو لم تصل. */
export class AttendanceError extends SetupClientError {
  readonly status: number;
  readonly details: { id?: string; inAt?: string; workDate?: string; fingerprint?: boolean; canAsk?: boolean; newPin?: boolean } | null;

  constructor(message: string, status: number, details: AttendanceError["details"] = null) {
    super(message);
    this.status = status;
    this.details = details;
  }
}

export const OFFLINE_TEXT = "الدوام يحتاج الاتصال، ولم يصل رد من الخادم.";

export type PayType = "Monthly" | "Hourly" | "Daily" | "None";
/** كل كم تصدر قسيمته. */
export type PayCycle = "Monthly" | "Weekly" | "Daily" | "Custom";

export interface StaffPayRate {
  payType: PayType;
  amount: number;
  effectiveFrom: string;
  payCycle?: PayCycle | null;
}

/** «طبيعة العمل» لكل الموظفين. attendance: أول يوم دوام لكل موظف. missing: داوموا أو باعوا مؤخراً بلا طبيعة عمل. */
export interface StaffPay {
  today: string;
  staff: { employeeId: string; current: StaffPayRate | null; history: (StaffPayRate & { savedAt: string; savedBy: string })[] }[];
  attendance: { employeeId: string; firstDay: string }[];
  missing: { employeeId: string; employeeName: string }[];
}

export function createAttendanceClient(session: DeviceSession) {
  const headers = deviceHeaders(session);

  async function send(path: string, method = "GET", body?: unknown): Promise<Response> {
    let response: Response;
    try {
      response = await fetch(`/api/attendance${path}`, {
        method,
        headers: body === undefined ? headers : { ...headers, "Content-Type": "application/json" },
        body: body === undefined ? undefined : JSON.stringify(body),
      });
    } catch {
      throw new AttendanceError(OFFLINE_TEXT, 0);
    }
    if (response.ok) return response;
    if (response.status === 401) throw new AttendanceError("انتهت الجلسة. سجّل الدخول مرة أخرى.", 401);
    const failure = (await response.json().catch(() => null)) as { message?: string; details?: AttendanceError["details"] } | null;
    const unanswered = !failure?.message && response.status >= 502;
    throw new AttendanceError(failure?.message?.trim() || (unanswered ? OFFLINE_TEXT : "تعذر تنفيذ طلب الدوام."), unanswered ? 0 : response.status, failure?.details ?? null);
  }

  async function json<T>(path: string, method = "GET", body?: unknown): Promise<T> {
    return (await send(path, method, body)).json() as Promise<T>;
  }

  const range = (from?: string, to?: string) => (from && to ? `?from=${from}&to=${to}` : "");
  const scoped = (scope: SettingScope, id: string | null) => `?scope=${scope}${id ? `&id=${id}` : ""}`;
  return {
    mine: (from?: string, to?: string) => json<MyAttendance>(`/mine${range(from, to)}`),
    punch: (input: PunchInput) => json<MyAttendance>("/punch", "POST", input),
    passkey: () => json<PasskeyOptions>("/passkey", "POST"),
    request: (input: CorrectionInput) => json<MyAttendance>("/requests", "POST", input),
    cancelRequest: (id: string) => json<MyAttendance>(`/requests/${id}/cancel`, "POST"),
    /** بداية عملية بيع: show حين يبيع ولم يسجل حضوره اليوم. */
    saleStarted: () => json<{ show: boolean }>("/sale-notice", "POST"),
    saleCheck: () => json<{ present: boolean; inAt: string | null }>("/sale-notice"),
    saleDismiss: () => json<unknown>("/sale-notice/dismiss", "POST"),
    /** phones: كم جوالاً للموظف وصله طلب البصمة. */
    askPhone: () => json<{ phones: number }>("/sale-notice/phone", "POST"),
    pushKey: () => json<{ key: string }>("/push"),
    pushSubscribe: (input: { endpoint: string; p256dh: string; auth: string }) => json<unknown>("/push", "POST", input),
    seen: () => json<unknown>("/requests/seen", "POST"),
    manage: (from: string, to: string) => json<ManagedAttendance>(`/manage${range(from, to)}`),
    log: (from: string, to: string) => json<{ rows: AttendanceLogEntry[] }>(`/manage/log${range(from, to)}`),
    decide: (id: string, input: DecisionInput) => json<{ message: string }>(`/manage/requests/${id}/decide`, "POST", input),
    savePeriod: (input: ManualInput) => json<{ message: string }>("/manage/periods", "POST", input),
    voidPeriod: (id: string, reason: string) => json<{ message: string }>(`/manage/periods/${id}/void`, "POST", { reason }),
    alerts: () => json<AttendanceAlerts>("/manage/alerts"),
    branchCode: (branchId: string) => json<{ code: string; expiresIn: number; branchName: string }>(`/manage/qr?branch=${branchId}`),
    network: () => json<{ address: string | null }>("/manage/network"),
    setLocation: (branchId: string, latitude: number, longitude: number) => json<{ message: string }>(`/manage/branches/${branchId}/location`, "PUT", { latitude, longitude }),
    resetPin: (employeeId: string) => json<{ message: string }>(`/manage/employees/${employeeId}/reset-pin`, "POST"),
    photo: async (id: string) => (await send(`/manage/photos/${id}`)).blob(),
    evidence: async (id: string) => (await send(`/manage/requests/${id}/evidence`)).blob(),
    settings: (scope: SettingScope = "General", id: string | null = null) => json<AttendanceSettings>(`/manage/settings${scoped(scope, id)}`),
    saveSettings: (values: SettingValues, scope: SettingScope = "General", id: string | null = null, from?: string) =>
      json<AttendanceSettings>(`/manage/settings${scoped(scope, id)}${from ? `&from=${from}` : ""}`, "PUT", values),
    saveGroup: (group: { id?: string; name: string; priority: number; members: string[] }) => json<AttendanceSettings>("/manage/groups", "PUT", group),
    removeGroup: (id: string) => json<AttendanceSettings>(`/manage/groups/${id}/remove`, "POST"),
    pay: () => json<StaffPay>("/manage/pay"),
    savePay: (employeeId: string, input: { payType: PayType; amount: number | null; effectiveFrom: string; payCycle: PayCycle | null }) => json<StaffPay>(`/manage/pay/${employeeId}`, "PUT", input),
    exportExcel: async (report: { title: string; meta: string[]; headers: string[]; rows: string[][] }) => (await send("/export", "POST", report)).blob(),
  };
}

export type AttendanceClient = ReturnType<typeof createAttendanceClient>;
