import { describe, expect, it } from "vitest";
import { buildShiftReportHtml, shiftReportSections, withReceipts, type ShiftReport } from "./CashShiftReport";

const end: ShiftReport = {
  countId: "end",
  countType: "ShiftEnd",
  countTypeLabel: "إنهاء شيفت",
  cashier: "شادي",
  branchName: "الفرع الأول",
  stationNumber: 1,
  stationName: "الكاشير",
  countedAt: "2026-12-16T18:00:00",
  attempt: 2,
  counted: 1190,
  cardAmount: 0,
  deferredAmount: 40,
  expected: 1200,
  difference: -10,
  status: "Shortage",
  justification: null,
  decision: null,
  startType: "ShiftReceive",
  startAt: "2026-12-16T10:00:00",
  startCashier: "سليم",
  openingAmount: 300,
  salesCount: 25,
  cashSales: 1000,
  cardSales: 200,
  creditSales: 150,
  otherSales: 0,
  totalSales: 1350,
  collections: 0,
  expenses: 50,
  budgets: 30,
  transfersIn: 0,
  transfersOut: 20,
  periodicCounts: [{ countId: "p", countedAt: "2026-12-16T14:00:00", cashier: "شادي", counted: 700, expected: 705, difference: -5, status: "Shortage", justification: null }],
  periodicShortage: 5,
  periodicSurplus: 0,
};

describe("shift report", () => {
  it("lists opening, sales by method, drawer movements, periodic errors and the end result", () => {
    const sections = shiftReportSections(end);
    const text = JSON.stringify(sections);
    expect(sections.map((section) => section.title)).toEqual([
      "إنهاء شيفت",
      "بداية الشيفت",
      "المبيعات (25 فاتورة)",
      "حركات الجرار",
      "الجرود الدورية خلال الشيفت (1)",
      "نهاية الشيفت",
    ]);
    expect(text).toContain("قيمة الجرار عند الاستلام");
    expect(text).toContain("₪ 300.00");
    expect(text).toContain("₪ 1,350.00");
    expect(text).toContain("نقص 5.00");
    expect(text).toContain("نقص 10.00");
    expect(text).toContain("بدون تبرير");
  });

  it("a shift receive report has only the handover", () => {
    const titles = shiftReportSections({ ...end, countType: "ShiftReceive", countTypeLabel: "استلام شيفت", status: "Matched", difference: 0 }).map((section) => section.title);
    expect(titles).toEqual(["استلام شيفت", "الشيفت السابق", "الاستلام"]);
  });

  it("prints on the receipt width and escapes names", () => {
    const html = buildShiftReportHtml({ ...end, cashier: "<b>x</b>" }, "58");
    expect(html).toContain("size: 58mm auto");
    expect(html).toContain("تقرير إنهاء شيفت");
    expect(html).toContain("&lt;b&gt;x&lt;/b&gt;");
    expect(html).not.toContain("<b>x</b>");
  });

  it("shows the receipts part of budgets and transfers for information only", () => {
    expect(withReceipts(1000, 0)).toBe("₪ 1,000.00");
    expect(withReceipts(1000)).toBe("₪ 1,000.00");
    expect(withReceipts(1000, 250)).toBe("₪ 1,000.00 (منها وصولات ₪ 250.00)");
    expect(withReceipts(-500, -150)).toBe("₪ -500.00 (منها وصولات ₪ 150.00)");
  });
});
