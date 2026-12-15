import { describe, expect, it } from "vitest";
import { describeRule, newRoutingRule, routingProblem, type RoutingRule } from "./membershipRouting";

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
});
