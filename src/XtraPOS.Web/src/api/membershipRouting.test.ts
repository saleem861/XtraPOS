import { describe, expect, it } from "vitest";
import { describeRule, endOfNextMonth, explainRule, newRoutingRule, periodState, routingProblem, type RoutingRule } from "./membershipRouting";

const rule = (patch: Partial<RoutingRule> = {}): RoutingRule => ({ ...newRoutingRule(0), ...patch });

describe("membership routing rules", () => {
  it("validates like the server", () => {
    expect(routingProblem([rule()])).toBe("");
    expect(routingProblem([rule({ windowDays: 3 })])).toContain("7 و730");
    expect(routingProblem([rule({ conditions: [{ kind: "InvoiceCount", value: 2.5, must: true }] })])).toContain("عدد صحيح");
    expect(routingProblem([rule({ conditions: [{ kind: "AverageDaysBetween", value: 0, must: true }] })])).toContain("يوم واحد");
    expect(routingProblem(Array.from({ length: 6 }, () => rule()))).toContain("5 قواعد");
  });

  it("describes required and optional conditions in plain words", () => {
    const text = describeRule(rule({
      membership: "NonMember",
      conditions: [
        { kind: "AverageSale", value: 100, must: true },
        { kind: "InvoiceCount", value: 4, must: false },
        { kind: "AverageDaysBetween", value: 10, must: false },
      ],
    }));
    expect(text).toBe("تحقق إجباري · من ليست لهم عضوية · متوسط قيمة الفاتورة ≥ 100 و (عدد الفواتير (تكرار الشراء) ≥ 4 أو متوسط الأيام بين فاتورة وأخرى ≤ 10) · آخر 90 يوماً");
  });

  it("checks customer types and the active period", () => {
    expect(routingProblem([rule({ conditions: [{ kind: "CustomerType", value: 0, must: true, types: [] }] })])).toContain("نوع زبون");
    expect(routingProblem([rule({ conditions: [{ kind: "CustomerType", value: 0, must: true, types: ["Price1"] }] })])).toBe("");
    expect(routingProblem([rule({ activeFrom: "2026-12-15", activeTo: "2026-12-01" })])).toContain("قبل تاريخ البداية");
    expect(endOfNextMonth(new Date(2026, 11, 15))).toBe("2027-01-31");
    expect(endOfNextMonth(new Date(2026, 0, 31))).toBe("2026-02-28");
    const period = rule({ activeFrom: "2026-12-15", activeTo: "2027-01-31" });
    expect(periodState(period, "2026-12-14")).toBe("upcoming");
    expect(periodState(period, "2027-01-31")).toBe("active");
    expect(periodState(period, "2027-02-01")).toBe("ended");
    expect(periodState(rule(), "2027-02-01")).toBe("open");
    expect(describeRule(rule({ ...period, conditions: [{ kind: "CustomerType", value: 0, must: true, types: ["Price1", "Dealer"] }] }), { Price1: "ذهبي", Dealer: "محل تجاري" }))
      .toBe("تحقق إجباري · كل الزبائن · نوع الزبون: ذهبي أو محل تجاري · آخر 90 يوماً · من 15/12/2026 حتى 31/01/2027");
  });

  it("explains each rule in plain words with a matching example customer", () => {
    const frequent = explainRule(rule({ conditions: [{ kind: "AverageDaysBetween", value: 3, must: true }] }));
    expect(frequent.meaning).toContain("يرجع ويشتري مرة كل 3 أيام أو أقل خلال آخر 90 يوماً");
    expect(frequent.example).toContain("يرجع كل 3 أيام تقريباً");
    const total = explainRule(rule({ membership: "NonMember", mode: "Optional", conditions: [{ kind: "TotalSales", value: 1000, must: true }] }));
    expect(total.meaning).toContain("كل زبون ليست له عضوية مجموع مشترياته 1,000 ₪ أو أكثر خلال آخر 90 يوماً");
    expect(total.meaning).toContain("«يجب إضافة عضوية لهذا الزبون»");
    expect(total.meaning).toContain("يستطيع البائع تخطيه");
    expect(total.example).toContain("بمجموع 1,000 ₪");
    const typeOnly = explainRule(rule({ conditions: [{ kind: "CustomerType", value: 0, must: true, types: ["Dealer"] }] }), { Dealer: "محل تجاري" });
    expect(typeOnly.meaning).toContain("كل زبون نوعه محل تجاري،");
    expect(typeOnly.example).toContain("حتى لو لم يشترِ من قبل");
  });
});
