import { deviceHeaders, SetupClientError } from "./client";
import type { DeviceSession } from "../types/setup";

/** «توجيه التحقق»: خصائص مشتريات الزبون خلال المدة. */
export type RoutingKind = "AverageSale" | "InvoiceCount" | "AverageDaysBetween" | "AverageProfit" | "TotalSales";
export type RoutingMembership = "Any" | "Member" | "NonMember";
export type RoutingMode = "Required" | "Optional";

export interface RoutingCondition {
  kind: RoutingKind;
  value: number;
  /** ضرورية: يجب أن تنطبق. غير ضرورية: يكفي أن تنطبق واحدة منها. */
  must: boolean;
}

export interface RoutingRule {
  name: string;
  enabled: boolean;
  membership: RoutingMembership;
  mode: RoutingMode;
  windowDays: number;
  conditions: RoutingCondition[];
}

export interface RoutingRuleSet {
  rules: RoutingRule[];
  isDefault: boolean;
  updatedAt: string | null;
  updatedByName: string | null;
  canManage: boolean;
  maxRules: number;
}

export interface RoutingDecision {
  action: "None" | "Verify" | "Enroll";
  required: boolean;
  ruleName: string | null;
  hasMembership: boolean | null;
}

export const routingKinds: { kind: RoutingKind; label: string; unit: string; atMost?: boolean; whole?: boolean }[] = [
  { kind: "AverageSale", label: "متوسط قيمة الفاتورة", unit: "₪ على الأقل" },
  { kind: "InvoiceCount", label: "عدد الفواتير (تكرار الشراء)", unit: "فاتورة على الأقل", whole: true },
  { kind: "AverageDaysBetween", label: "متوسط الأيام بين فاتورة وأخرى", unit: "يوم على الأكثر", atMost: true, whole: true },
  { kind: "AverageProfit", label: "متوسط ربح الفاتورة", unit: "₪ على الأقل" },
  { kind: "TotalSales", label: "مجموع المشتريات", unit: "₪ على الأقل" },
];

export function newRoutingRule(index: number): RoutingRule {
  return { name: `القاعدة ${index + 1}`, enabled: true, membership: "Any", mode: "Required", windowDays: 90, conditions: [] };
}

/** يتحقق كما يتحقق الخادم، ويرجع أول مشكلة أو نصاً فارغاً. */
export function routingProblem(rules: RoutingRule[], maxRules = 5): string {
  if (rules.length > maxRules) return `الحد الأعلى ${maxRules} قواعد.`;
  for (const [index, rule] of rules.entries()) {
    const label = `القاعدة ${index + 1}`;
    if (rule.name.trim().length > 60) return `${label}: الاسم أطول من 60 حرفاً.`;
    if (!Number.isInteger(rule.windowDays) || rule.windowDays < 7 || rule.windowDays > 730) return `${label}: مدة الاحتساب بين 7 و730 يوماً.`;
    for (const condition of rule.conditions) {
      const spec = routingKinds.find((item) => item.kind === condition.kind);
      if (!spec) return `${label}: خاصية غير معروفة.`;
      if (!Number.isFinite(condition.value) || condition.value < 0) return `${label}: أدخل قيمة صحيحة لـ«${spec.label}».`;
      if (spec.whole && !Number.isInteger(condition.value)) return `${label}: «${spec.label}» عدد صحيح.`;
      if (condition.kind === "AverageDaysBetween" && condition.value < 1) return `${label}: متوسط الأيام يوم واحد على الأقل.`;
    }
  }
  return "";
}

/** وصف قصير للقاعدة كما يقرؤه المدير. */
export function describeRule(rule: RoutingRule): string {
  const who = rule.membership === "Member" ? "من لهم عضوية" : rule.membership === "NonMember" ? "من ليست لهم عضوية" : "كل الزبائن";
  const mode = rule.mode === "Required" ? "تحقق إجباري" : "تحقق اختياري";
  const text = (condition: RoutingCondition) => {
    const spec = routingKinds.find((item) => item.kind === condition.kind);
    return `${spec?.label ?? condition.kind} ${spec?.atMost ? "≤" : "≥"} ${condition.value}`;
  };
  const musts = rule.conditions.filter((condition) => condition.must).map(text);
  const anys = rule.conditions.filter((condition) => !condition.must).map(text);
  const parts = [...musts];
  if (anys.length) parts.push(anys.length === 1 ? anys[0] : `(${anys.join(" أو ")})`);
  return `${mode} · ${who}${parts.length ? ` · ${parts.join(" و ")}` : ""} · آخر ${rule.windowDays} يوماً`;
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (response.status === 403) throw new SetupClientError("لا تملك صلاحية هذه الشاشة.");
  if (!response.ok) {
    const body = await response.json().catch(() => ({})) as { message?: string };
    throw new SetupClientError(body.message?.trim() || fallback);
  }
  return (await response.json()) as T;
}

export function createMembershipRoutingClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async rules() {
      const response = await fetch("/api/customers/membership-routing", { headers });
      return readJson<RoutingRuleSet>(response, "تعذر قراءة قواعد توجيه التحقق.");
    },
    async save(rules: RoutingRule[]) {
      const response = await fetch("/api/customers/membership-routing", {
        method: "PUT",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify({ rules }),
      });
      return readJson<{ ruleSetId: string; relayed: boolean; message: string }>(response, "تعذر حفظ قواعد توجيه التحقق.");
    },
    async decide(customerId: string) {
      const response = await fetch(`/api/pos/membership-routing/${encodeURIComponent(customerId)}`, { headers });
      return readJson<RoutingDecision>(response, "تعذر قراءة توجيه التحقق.");
    },
  };
}
