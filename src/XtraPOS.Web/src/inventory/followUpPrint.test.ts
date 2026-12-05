import { describe, expect, it } from "vitest";
import { buildFollowUpPrintHtml, buildSupplyRequestPrintHtml, escapePrintHtml } from "./followUpPrint";

describe("follow-up PDF", () => {
  it("builds the legacy report: title, tab, filters, count and zebra rows, escaping text", () => {
    const html = buildFollowUpPrintHtml({
      tabTitle: "مطلوب شراء",
      columns: ["رقم الصنف", "اسم الصنف", "الكمية المطلوب شراؤها"],
      rows: [["650", "فحم <سريع>", "4"], ["224", "رأس", "2"]],
      filters: ["من تاريخ: 01/12/2026", "إلى تاريخ: 05/12/2026"],
      generatedAt: "05/12/2026 20:50",
    });
    expect(html).toContain("تقرير معالجة النواقص");
    expect(html).toContain('<h2 class="tab">مطلوب شراء</h2>');
    expect(html).toContain("من تاريخ: 01/12/2026");
    expect(html).toContain("عدد الأصناف: 2");
    expect(html).toContain("فحم &lt;سريع&gt;");
    expect(html).toContain('<td class="num" style="background:#E7EDF4">4</td>');
    expect(html).toContain("طباعة / حفظ PDF");
  });

  it("shows the empty line when nothing matches the filters", () => {
    const html = buildFollowUpPrintHtml({ tabTitle: "المخزن", columns: ["أ", "ب"], rows: [], filters: [], generatedAt: "—" });
    expect(html).toContain('<td colspan="2">لا توجد أصناف ضمن الفلاتر المحددة</td>');
  });

  it("prints a supply request with item count and total quantity", () => {
    const html = buildSupplyRequestPrintHtml({
      requestNumber: "7", supplierName: "أبو أحمد", referralTime: "05/12/2026 10:00",
      items: [{ itemNumber: "650", itemName: "فحم", quantity: "4", amount: 4 }, { itemNumber: "224", itemName: null, quantity: "2.5", amount: 2.5 }],
    });
    expect(html).toContain("<h1>طلب تزويد بضاعة</h1>");
    expect(html).toContain("التاجر: أبو أحمد");
    expect(html).toContain("عدد الأصناف: 2");
    expect(html).toContain("إجمالي الكمية: 6.5");
  });

  it("escapes quotes and ampersands", () => {
    expect(escapePrintHtml('a & "b"')).toBe("a &amp; &quot;b&quot;");
  });
});
