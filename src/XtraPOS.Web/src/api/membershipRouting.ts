import { deviceHeaders, SetupClientError } from "./client";
import type { DeviceSession } from "../types/setup";

/** «توجيه التحقق»: خصائص مشتريات الزبون خلال المدة. */
export type RoutingKind = "AverageSale" | "InvoiceCount" | "AverageDaysBetween" | "AverageProfit" | "TotalSales" | "CustomerType";
export type RoutingMembership = "Any" | "Member" | "NonMember";
export type RoutingMode = "Required" | "Optional";

export interface RoutingCondition {
  kind: RoutingKind;
  value: number;
  /** ضرورية: يجب أن تنطبق. غير ضرورية: يكفي أن تنطبق واحدة منها. */
  must: boolean;
  /** «نوع الزبون» فقط: رموز التسعيرة المختارة (ذهبي = Price1، محل تجاري = Dealer…). */
  types?: string[];
}

export interface RoutingRule {
  name: string;
  enabled: boolean;
  membership: RoutingMembership;
  mode: RoutingMode;
  windowDays: number;
  conditions: RoutingCondition[];
  /** فترة التفعيل بتوقيت الخليل (yyyy-mm-dd)، واليومان ضمنها. null = مفتوحة. */
  activeFrom?: string | null;
  activeTo?: string | null;
}

export interface RoutingRuleSet {
  rules: RoutingRule[];
  /** زبائن مستثنون من التحقق (CustomerID). */
  excluded: string[];
  /** كل من له عضوية مسجلة يمسح الرمز إجبارياً، ولا يأخذ خصمه قبل المسح. */
  allMembers: boolean;
  /** «متابعة البيع بالخصم»: الزبون المُدخل رقمه يأخذ خصمه ولو لم يتحقق. الافتراضي نعم. */
  continueWithDiscount?: boolean;
  isDefault: boolean;
  updatedAt: string | null;
  updatedByName: string | null;
  canManage: boolean;
  maxRules: number;
}

export interface RoutingPreviewCustomer {
  customerId: string;
  customerNumber: string | null;
  name: string;
  priceName: string | null;
  hasMembership: boolean;
  action: "Verify" | "Enroll";
  required: boolean;
  ruleName: string | null;
  invoices: number;
  total: number;
  excluded: boolean;
}

export interface RoutingPreview {
  customers: RoutingPreviewCustomer[];
  total: number;
  limit: number;
}

export type RoutingOutcome = "Shown" | "Verified" | "Enrolled" | "Refused" | "Mismatch" | "Skipped";

export interface RoutingEventRow {
  at: string;
  branchName: string | null;
  customerNumber: string | null;
  customerName: string | null;
  cashierName: string | null;
  ruleName: string | null;
  action: "Verify" | "Enroll";
  required: boolean;
  outcome: RoutingOutcome;
}

export const routingOutcomes: { outcome: RoutingOutcome; label: string; tone: "ok" | "bad" | "warn" | "muted" }[] = [
  { outcome: "Verified", label: "تم التحقق", tone: "ok" },
  { outcome: "Enrolled", label: "أُضيفت عضوية", tone: "ok" },
  { outcome: "Refused", label: "الزبون رفض", tone: "bad" },
  { outcome: "Mismatch", label: "حساب غير مطابق", tone: "bad" },
  { outcome: "Skipped", label: "تخطي", tone: "warn" },
  { outcome: "Shown", label: "لم يُحسم", tone: "muted" },
];

export interface RoutingDecision {
  action: "None" | "Verify" | "Enroll";
  required: boolean;
  ruleName: string | null;
  hasMembership: boolean | null;
  /** «التقيد بالتحقق»: false = لا خصم للزبون إلا بعد التحقق ببطاقة عضويته. غير مذكور (برنامج أقدم) = يتابع بالخصم. */
  continueWithDiscount?: boolean;
}

export const customerTypeLabel = "نوع الزبون";

/** خصائص المشتريات (رقمية). «نوع الزبون» خاصية مستقلة تُختار فيها أنواع. */
export const routingKinds: { kind: RoutingKind; label: string; unit: string; atMost?: boolean; whole?: boolean }[] = [
  { kind: "AverageSale", label: "متوسط قيمة الفاتورة", unit: "₪ على الأقل" },
  { kind: "InvoiceCount", label: "عدد الفواتير (تكرار الشراء)", unit: "فاتورة على الأقل", whole: true },
  { kind: "AverageDaysBetween", label: "متوسط الأيام بين فاتورة وأخرى", unit: "يوم على الأكثر", atMost: true, whole: true },
  { kind: "AverageProfit", label: "متوسط ربح الفاتورة", unit: "₪ على الأقل" },
  { kind: "TotalSales", label: "مجموع المشتريات", unit: "₪ على الأقل" },
];

export function newRoutingRule(index: number): RoutingRule {
  return { name: `القاعدة ${index + 1}`, enabled: true, membership: "Any", mode: "Required", windowDays: 90, conditions: [], activeFrom: null, activeTo: null };
}

/** يتحقق كما يتحقق الخادم، ويرجع أول مشكلة أو نصاً فارغاً. */
export function routingProblem(rules: RoutingRule[], maxRules = 5): string {
  if (rules.length > maxRules) return `الحد الأعلى ${maxRules} قواعد.`;
  for (const [index, rule] of rules.entries()) {
    const label = `القاعدة ${index + 1}`;
    if (rule.name.trim().length > 60) return `${label}: الاسم أطول من 60 حرفاً.`;
    if (!Number.isInteger(rule.windowDays) || rule.windowDays < 7 || rule.windowDays > 730) return `${label}: مدة الاحتساب بين 7 و730 يوماً.`;
    if (rule.activeFrom && rule.activeTo && rule.activeTo < rule.activeFrom) return `${label}: تاريخ النهاية قبل تاريخ البداية.`;
    for (const condition of rule.conditions) {
      if (condition.kind === "CustomerType") {
        if (!condition.types?.length) return `${label}: اختر نوع زبون واحداً على الأقل.`;
        continue;
      }
      const spec = routingKinds.find((item) => item.kind === condition.kind);
      if (!spec) return `${label}: خاصية غير معروفة.`;
      if (!Number.isFinite(condition.value) || condition.value < 0) return `${label}: أدخل قيمة صحيحة لـ«${spec.label}».`;
      if (spec.whole && !Number.isInteger(condition.value)) return `${label}: «${spec.label}» عدد صحيح.`;
      if (condition.kind === "AverageDaysBetween" && condition.value < 1) return `${label}: متوسط الأيام يوم واحد على الأقل.`;
    }
  }
  return "";
}

/** yyyy-mm-dd بتوقيت الجهاز. */
export function localDay(date = new Date()): string {
  const pad = (value: number) => String(value).padStart(2, "0");
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

/** آخر يوم في الشهر القادم (مثال المالك: «من اليوم حتى نهاية الشهر القادم»). */
export function endOfNextMonth(date = new Date()): string {
  return localDay(new Date(date.getFullYear(), date.getMonth() + 2, 0));
}

/** حالة فترة التفعيل اليوم. */
export function periodState(rule: RoutingRule, today = localDay()): "open" | "active" | "upcoming" | "ended" {
  if (!rule.activeFrom && !rule.activeTo) return "open";
  if (rule.activeFrom && today < rule.activeFrom) return "upcoming";
  if (rule.activeTo && today > rule.activeTo) return "ended";
  return "active";
}

/** وصف قصير للقاعدة كما يقرؤه المدير. typeNames: رمز التسعيرة ← اسمها. */
export function describeRule(rule: RoutingRule, typeNames: Record<string, string> = {}): string {
  const who = rule.membership === "Member" ? "من لهم عضوية" : rule.membership === "NonMember" ? "من ليست لهم عضوية" : "كل الزبائن";
  const mode = rule.mode === "Required" ? "تحقق إجباري" : "تحقق اختياري";
  const text = (condition: RoutingCondition) => {
    if (condition.kind === "CustomerType") {
      const names = (condition.types ?? []).map((code) => typeNames[code] ?? code);
      return `${customerTypeLabel}: ${names.join(" أو ") || "—"}`;
    }
    const spec = routingKinds.find((item) => item.kind === condition.kind);
    return `${spec?.label ?? condition.kind} ${spec?.atMost ? "≤" : "≥"} ${condition.value}`;
  };
  const musts = rule.conditions.filter((condition) => condition.must).map(text);
  const anys = rule.conditions.filter((condition) => !condition.must).map(text);
  const parts = [...musts];
  if (anys.length) parts.push(anys.length === 1 ? anys[0] : `(${anys.join(" أو ")})`);
  const day = (value: string) => value.split("-").reverse().join("/");
  const period = rule.activeFrom && rule.activeTo ? ` · من ${day(rule.activeFrom)} حتى ${day(rule.activeTo)}`
    : rule.activeFrom ? ` · ابتداءً من ${day(rule.activeFrom)}`
      : rule.activeTo ? ` · حتى ${day(rule.activeTo)}` : "";
  return `${mode} · ${who}${parts.length ? ` · ${parts.join(" و ")}` : ""} · آخر ${rule.windowDays} يوماً${period}`;
}

const money = (value: number) => Math.round(value).toLocaleString("en-US");
const times = (count: number) => (count === 1 ? "مرة واحدة" : count === 2 ? "مرتين" : count <= 10 ? `${count} مرات` : `${count} مرة`);
const days = (count: number) => (count === 1 ? "يوم" : count === 2 ? "يومين" : count <= 10 ? `${count} أيام` : `${count} يوماً`);

/** الخاصية بكلام بسيط. */
function plain(condition: RoutingCondition, typeNames: Record<string, string>): string {
  const v = condition.value;
  switch (condition.kind) {
    case "CustomerType": return `نوعه ${(condition.types ?? []).map((code) => typeNames[code] ?? code).join(" أو ") || "—"}`;
    case "AverageSale": return `متوسط فاتورته ${money(v)} ₪ أو أكثر`;
    case "InvoiceCount": return `اشترى ${times(Math.max(1, v))} أو أكثر`;
    case "AverageDaysBetween": return `يرجع ويشتري مرة كل ${days(Math.max(1, v))} أو أقل`;
    case "AverageProfit": return `يربّحك ${money(v)} ₪ أو أكثر في الفاتورة بالمتوسط`;
    case "TotalSales": return `مجموع مشترياته ${money(v)} ₪ أو أكثر`;
    default: return condition.kind;
  }
}

/**
 * شرح القاعدة بكلام بسيط ومثال زبون بأرقام تنطبق عليه، يتغيران مع ما يكتبه المدير.
 * المثال يحقق كل الخصائص الضرورية وأول خاصية غير ضرورية.
 */
export function explainRule(rule: RoutingRule, typeNames: Record<string, string> = {}): { meaning: string; example: string } {
  const who = rule.membership === "Member" ? "له عضوية" : rule.membership === "NonMember" ? "ليست له عضوية" : "";
  const musts = rule.conditions.filter((condition) => condition.must);
  const anys = rule.conditions.filter((condition) => !condition.must);
  const parts = musts.map((condition) => plain(condition, typeNames));
  if (anys.length === 1) parts.push(plain(anys[0], typeNames));
  else if (anys.length > 1) parts.push(`(${anys.map((condition) => plain(condition, typeNames)).join("، أو ")})`);
  const usesPurchases = rule.conditions.some((condition) => condition.kind !== "CustomerType");
  const subject = `كل زبون${who ? ` ${who}` : ""}${parts.length ? ` ${parts.join("، و")}` : ""}${usesPurchases ? ` خلال آخر ${rule.windowDays} يوماً` : ""}`;
  const screen = rule.membership === "NonMember" ? "«يجب إضافة عضوية لهذا الزبون»"
    : rule.membership === "Member" ? "«يجب التحقق من عضوية هذا الزبون»"
      : "«يجب التحقق» (أو «يجب إضافة عضوية» إن لم تكن له)";
  const then = rule.mode === "Required"
    ? "ولا يكتمل البيع حتى يمسح الزبون الرمز أو يضغط البائع «الزبون رفض» فينزل سعره درجة."
    : "ويستطيع البائع تخطيه.";
  const period = rule.activeFrom || rule.activeTo
    ? ` تعمل القاعدة${rule.activeFrom ? ` من ${rule.activeFrom.split("-").reverse().join("/")}` : ""}${rule.activeTo ? ` حتى ${rule.activeTo.split("-").reverse().join("/")}` : ""} فقط.`
    : "";
  const meaning = `يعني: ${subject}، حين يُدخله البائع في البيع تظهر له ${screen}، ${then}${period}`;

  // زبون مثال تنطبق عليه القاعدة.
  const picked = [...musts, ...(anys.length ? [anys[0]] : [])];
  const value = (kind: RoutingKind) => picked.find((condition) => condition.kind === kind)?.value;
  const type = picked.find((condition) => condition.kind === "CustomerType");
  const gap = value("AverageDaysBetween");
  let count = Math.max(value("InvoiceCount") ?? 0, gap ? 2 : 0, 1);
  if (gap) count = Math.max(count, Math.min(Math.floor(rule.windowDays / Math.max(1, gap)) + 1, 30));
  else if (!value("InvoiceCount")) count = Math.max(count, 4);
  let average = Math.max(value("AverageSale") ?? 0, Math.ceil((value("TotalSales") ?? 0) / count), 1);
  if (!value("AverageSale") && !value("TotalSales")) average = Math.max(average, 120);
  const total = average * count;
  const profit = value("AverageProfit");
  const bits = [`اشترى خلال آخر ${rule.windowDays} يوماً ${times(count)} بمجموع ${money(total)} ₪ (متوسط الفاتورة ${money(average)} ₪`];
  if (profit !== undefined) bits[0] += `، وربح الفاتورة ${money(Math.max(profit, 1))} ₪`;
  bits[0] += ")";
  if (gap) bits.push(`يرجع كل ${days(Math.max(1, gap))} تقريباً`);
  const typeName = type ? ` ${(type.types ?? []).map((code) => typeNames[code] ?? code)[0] ?? ""}` : "";
  const member = rule.membership === "Member" ? " له عضوية" : rule.membership === "NonMember" ? " بلا عضوية" : "";
  const example = !usesPurchases
    ? `مثال: أي زبون${typeName}${member} تُدخله في البيع تشمله القاعدة، حتى لو لم يشترِ من قبل.`
    : `مثال: زبون${typeName}${member} ${bits.join("، و")} ← تشمله القاعدة.`;
  return { meaning, example };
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
    async save(rules: RoutingRule[], excluded: string[] = [], allMembers = true, continueWithDiscount = true) {
      const response = await fetch("/api/customers/membership-routing", {
        method: "PUT",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify({ rules, excluded, allMembers, continueWithDiscount }),
      });
      return readJson<{ ruleSetId: string; relayed: boolean; message: string }>(response, "تعذر حفظ قواعد توجيه التحقق.");
    },
    async preview(rules: RoutingRule[], excluded: string[], allMembers = true) {
      const response = await fetch("/api/customers/membership-routing/preview", {
        method: "POST",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify({ rules, excluded, allMembers }),
      });
      return readJson<RoutingPreview>(response, "تعذر استعراض الزبائن.");
    },
    /** حدث من شاشة البيع؛ لا يوقف البيع إن فشل. */
    record(event: { customerId: string; saleContextId: string | null; ruleName: string | null; action: string; required: boolean; outcome: RoutingOutcome }) {
      void fetch("/api/customers/membership-routing/events", {
        method: "POST",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify(event),
      }).catch(() => undefined);
    },
    async events(from: string, to: string) {
      const query = new URLSearchParams({ from, to });
      const response = await fetch(`/api/customers/membership-routing/events?${query}`, { headers });
      return readJson<{ from: string; to: string; rows: RoutingEventRow[] }>(response, "تعذر قراءة سجل التحقق.");
    },
    async decide(customerId: string) {
      const response = await fetch(`/api/pos/membership-routing/${encodeURIComponent(customerId)}`, { headers });
      return readJson<RoutingDecision>(response, "تعذر قراءة توجيه التحقق.");
    },
  };
}
