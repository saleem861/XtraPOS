import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

export type StaffAuditStatus = "Pending" | "Matched" | "Inquiry" | "Mismatch" | "NotApplicable";
export type StaffAuditFollowUp = "" | "Referred" | "Corrected";

export interface StaffAuditCardItem { code: string; name: string; weight: number; check: string; record: string }
export interface StaffAuditRole { code: string; name: string; goal: string; items: StaffAuditCardItem[] }

export interface StaffAuditSetup {
  canManageAll: boolean;
  canApprove: boolean;
  scopedBranchId: string | null;
  roles: StaffAuditRole[];
  statuses: { code: StaffAuditStatus; name: string }[];
  branches: { id: string; name: string }[];
  employees: { id: string; name: string; number: string | null; isSelf: boolean }[];
}

export interface StaffAuditItemScore {
  code: string;
  name: string;
  weight: number;
  total: number;
  matched: number;
  decided: number;
  pending: number;
  notApplicable: number;
  points: number | null;
  state: "Excluded" | "Missing" | "Partial" | "Done";
}

export interface StaffAuditScore {
  score: number | null;
  grade: string | null;
  action: string | null;
  state: "NoScore" | "Preliminary" | "Final";
  stateText: string;
  coverage: number;
  required: number;
  decided: number;
  matched: number;
  pending: number;
  severeCount: number;
  shortage: number;
  excess: number;
  countedWeight: number;
  items: StaffAuditItemScore[];
}

export interface StaffAuditCheck {
  checkId: string;
  branchId: string | null;
  branchName: string | null;
  stationNumber: number | null;
  employeeId: string;
  employeeName: string;
  role: string;
  itemCode: string;
  itemName: string;
  checkDate: string;
  reference: string | null;
  methods: string | null;
  expected: number | null;
  actual: number | null;
  difference: number | null;
  status: StaffAuditStatus;
  statusText: string;
  responsible: boolean;
  severe: boolean;
  followUp: StaffAuditFollowUp | null;
  note: string | null;
  evidence: string | null;
  assigneeName: string | null;
  dueDate: string | null;
  overdue: boolean;
  auditorName: string;
  createdAt: string;
  updatedAt: string | null;
  updatedByName: string | null;
}

export interface StaffAuditApproval { score: number; grade: string; coverage: number; approvedBy: string; approvedAt: string }

export interface StaffAuditChecks {
  month: string;
  role: StaffAuditRole;
  score: StaffAuditScore;
  approval: StaffAuditApproval | null;
  checks: StaffAuditCheck[];
  isSelf: boolean;
  canApprove: boolean;
}

export interface StaffAuditOverviewRow {
  employeeId: string;
  employeeName: string;
  role: string;
  roleName: string;
  checks: number;
  score: StaffAuditScore;
  approved: boolean;
  openCases: number;
  overdue: number;
}

export interface StaffAuditCheckInput {
  employeeId: string;
  role: string;
  itemCode: string;
  branchId: string | null;
  stationNumber: number | null;
  checkDate: string;
  reference: string;
  methods: string;
  expected: number | null;
  actual: number | null;
  status: StaffAuditStatus;
  responsible: boolean;
  severe: boolean;
  followUp: StaffAuditFollowUp;
  note: string;
  evidence: string;
  assigneeName: string;
  dueDate: string | null;
}

export interface StaffAuditHistoryRow {
  changedAt: string;
  changedBy: string;
  action: "Create" | "Update";
  changes: Record<string, { from: string | null; to: string | null }>;
}

/** طرق التحقق كما في الدليل (الخطوة 3). */
export const VERIFY_METHODS = ["عدّ", "كاميرا", "مستند", "كشف بنك", "تأكيد من زبون أو تاجر", "مطابقة سجلين مستقلين"];

export const FIELD_NAMES: Record<string, string> = {
  BranchID: "الفرع", BranchName: "الفرع", StationNumber: "النقطة", EmployeeID: "الموظف", EmployeeName: "الموظف", RoleCode: "الصفة",
  ItemCode: "البند", CheckDate: "التاريخ", Reference: "المرجع", Methods: "طرق التحقق", Expected: "المتوقع", Actual: "الفعلي",
  Status: "النتيجة", Responsible: "ثبتت المسؤولية", Severe: "مخالفة جسيمة", FollowUp: "المتابعة", Note: "الملاحظة",
  Evidence: "الدليل", AssigneeName: "المتابِع", DueDate: "المهلة",
};

export const FOLLOW_UP_TEXT: Record<string, string> = { Referred: "محال للإدارة", Corrected: "تم التصحيح" };

export function thisMonth(date = new Date()) {
  return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, "0")}`;
}

/** فرق الفحص = الفعلي − المتوقع (السالب عجز). فارغ إن نقصت قيمة. */
export function difference(expected: number | null, actual: number | null) {
  return expected == null || actual == null ? null : Math.round((actual - expected) * 10000) / 10000;
}

export function scoreText(score: number | null) {
  return score == null ? "—" : score.toFixed(1);
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (!response.ok) {
    let message = response.status === 403 ? "هذه الشاشة للمشرف والمدير فقط." : fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) message = body.message;
    } catch {
      // نص الخطأ الافتراضي.
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as T;
}

export function createStaffAuditClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  const json = { ...headers, "Content-Type": "application/json" };
  const query = (values: Record<string, string | null | undefined>) =>
    new URLSearchParams(Object.entries(values).filter((entry): entry is [string, string] => !!entry[1])).toString();
  return {
    async setup() {
      return readJson<StaffAuditSetup>(await fetch("/api/staff-audit/setup", { headers }), "تعذر تحميل تقييم الموظفين.");
    },
    async checks(employeeId: string, role: string, month: string, branchId: string) {
      const response = await fetch(`/api/staff-audit/checks?${query({ employeeId, role, month, branchId })}`, { headers });
      return readJson<StaffAuditChecks>(response, "تعذر تحميل الفحوص.");
    },
    async overview(month: string, branchId: string) {
      const response = await fetch(`/api/staff-audit/overview?${query({ month, branchId })}`, { headers });
      return readJson<{ month: string; rows: StaffAuditOverviewRow[] }>(response, "تعذر تحميل تقرير الشهر.");
    },
    async save(input: StaffAuditCheckInput, checkId?: string) {
      const response = await fetch(checkId ? `/api/staff-audit/checks/${encodeURIComponent(checkId)}` : "/api/staff-audit/checks", {
        method: checkId ? "PUT" : "POST",
        headers: json,
        body: JSON.stringify({ ...input, followUp: input.followUp || null, dueDate: input.dueDate || null }),
      });
      return readJson<{ checkId: string; message: string }>(response, "تعذر حفظ الفحص.");
    },
    async history(checkId: string) {
      const response = await fetch(`/api/staff-audit/checks/${encodeURIComponent(checkId)}/history`, { headers });
      return readJson<{ rows: StaffAuditHistoryRow[] }>(response, "تعذر تحميل السجل.");
    },
    async approve(employeeId: string, role: string, month: string) {
      const response = await fetch("/api/staff-audit/approve", { method: "POST", headers: json, body: JSON.stringify({ employeeId, role, month }) });
      return readJson<{ message: string }>(response, "تعذر اعتماد العلامة.");
    },
  };
}

export type StaffAuditClient = ReturnType<typeof createStaffAuditClient>;
