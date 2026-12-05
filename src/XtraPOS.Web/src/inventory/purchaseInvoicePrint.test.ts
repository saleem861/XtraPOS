import { describe, expect, it } from "vitest";
import { buildPurchaseInvoiceHtml } from "./purchaseInvoicePrint";

describe("purchase invoice print", () => {
  it("prints the company, both invoice numbers and escaped lines with the total", () => {
    const html = buildPurchaseInvoiceHtml({
      companyName: "المتجر", branchName: "المخزن", invoiceNumber: 125, supplierName: "مؤسسة <الأمل>", supplierInvoiceNumber: "A-9",
      paymentText: "آجل", invoiceDate: "2026-12-05", statusText: "مثبّتة", notes: "", userName: "مشرف",
      lines: [{ itemNumber: "100", itemName: "سكر", quantity: 10, unitCost: 11, lineTotal: 110 }],
    });
    expect(html).toContain("فاتورة شراء");
    expect(html).toContain("رقم 125");
    expect(html).toContain("A-9");
    expect(html).toContain("05/12/2026");
    expect(html).toContain("مؤسسة &lt;الأمل&gt;");
    expect(html).toContain("المجموع: 110.00");
    expect(buildPurchaseInvoiceHtml({
      companyName: "", branchName: "", invoiceNumber: null, supplierName: "", supplierInvoiceNumber: "", paymentText: "", invoiceDate: "",
      statusText: "", notes: "", userName: "", lines: [],
    }, false)).not.toContain("window.print()");
  });
});
