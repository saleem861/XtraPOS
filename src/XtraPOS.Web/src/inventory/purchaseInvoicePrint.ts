import { formatDate } from "../dateFormat";
import { escapePrintHtml } from "./followUpPrint";

export const PURCHASE_PRINT_TITLE = "فاتورة شراء";

export interface PurchasePrintInvoice {
  companyName: string;
  branchName: string;
  invoiceNumber: number | null;
  supplierName: string;
  supplierInvoiceNumber: string;
  paymentText: string;
  invoiceDate: string;
  statusText: string;
  notes: string;
  userName: string;
  lines: { itemNumber: string; itemName: string; quantity: number; unitCost: number; lineTotal: number }[];
}

const money = (value: number) => value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 4 });
const qty = (value: number) => value.toLocaleString("en-US", { maximumFractionDigits: 4 });

/** تقرير الفاتورة كما في القديم (اسم الشركة والتاريخ)، صفحة A4 تُطبع أو تُحفظ PDF. يُستعمل للمعاينة والطباعة. */
export function buildPurchaseInvoiceHtml(invoice: PurchasePrintInvoice, withPrintButton = true): string {
  const rows = invoice.lines
    .map((line, index) => `<tr>
        <td class="num">${index + 1}</td>
        <td>${escapePrintHtml(line.itemNumber)}</td>
        <td>${escapePrintHtml(line.itemName)}</td>
        <td class="num">${escapePrintHtml(qty(line.quantity))}</td>
        <td class="num">${escapePrintHtml(money(line.unitCost))}</td>
        <td class="num">${escapePrintHtml(money(line.lineTotal))}</td>
      </tr>`)
    .join("");
  const total = invoice.lines.reduce((sum, line) => sum + line.lineTotal, 0);
  const quantity = invoice.lines.reduce((sum, line) => sum + line.quantity, 0);
  const number = invoice.invoiceNumber === null ? "—" : String(invoice.invoiceNumber);
  return `<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>${escapePrintHtml(`${PURCHASE_PRINT_TITLE} ${number}`)}</title>
<style>
  @page { size: A4; margin: 14mm; }
  body { font-family: Tahoma, Arial, sans-serif; color: #10233f; direction: rtl; margin: 0; padding: 12px; }
  header { display: flex; justify-content: space-between; align-items: flex-start; border-bottom: 2px solid #0b3f6b; padding-bottom: 8px; }
  header h1 { margin: 0; font-size: 22px; }
  header .company { font-size: 18px; font-weight: 700; }
  .meta { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 4px 24px; margin: 12px 0; font-size: 14px; }
  .meta b { color: #475467; font-weight: 400; }
  table { width: 100%; border-collapse: collapse; margin-top: 8px; font-size: 13px; }
  th, td { border: 1px solid #9aa8b8; padding: 6px 8px; text-align: right; }
  th { background: #e8eef5; }
  .num { text-align: center; direction: ltr; }
  .totals { display: flex; justify-content: space-between; margin-top: 12px; font-weight: 700; font-size: 16px; }
  .notes { margin-top: 10px; font-size: 13px; }
  .sign { display: flex; justify-content: space-between; margin-top: 40px; font-size: 13px; }
  button { margin-bottom: 12px; padding: 8px 16px; font: inherit; }
  @media print { button { display: none; } body { padding: 0; } }
</style>
</head>
<body>
${withPrintButton ? '<button type="button" onclick="window.print()">طباعة / حفظ PDF</button>' : ""}
<header>
  <div><div class="company">${escapePrintHtml(invoice.companyName)}</div><div>${escapePrintHtml(invoice.branchName)}</div></div>
  <div><h1>${escapePrintHtml(PURCHASE_PRINT_TITLE)}</h1><div>رقم ${escapePrintHtml(number)}</div></div>
</header>
<div class="meta">
  <div><b>التاجر:</b> ${escapePrintHtml(invoice.supplierName || "—")}</div>
  <div><b>رقم فاتورة التاجر:</b> ${escapePrintHtml(invoice.supplierInvoiceNumber || "—")}</div>
  <div><b>التاريخ:</b> ${escapePrintHtml(formatDate(invoice.invoiceDate))}</div>
  <div><b>طريقة الدفع:</b> ${escapePrintHtml(invoice.paymentText)}</div>
  <div><b>الحالة:</b> ${escapePrintHtml(invoice.statusText)}</div>
  <div><b>الموظف:</b> ${escapePrintHtml(invoice.userName)}</div>
</div>
<table>
<thead><tr><th class="num">#</th><th>رقم الصنف</th><th>اسم الصنف</th><th class="num">الكمية</th><th class="num">التكلفة</th><th class="num">الإجمالي</th></tr></thead>
<tbody>${rows}</tbody>
</table>
<div class="totals"><span>عدد الأصناف: ${invoice.lines.length} · إجمالي الكمية: ${escapePrintHtml(qty(quantity))}</span><span>المجموع: ${escapePrintHtml(money(total))}</span></div>
${invoice.notes.trim() ? `<div class="notes"><b>ملاحظات:</b> ${escapePrintHtml(invoice.notes)}</div>` : ""}
<div class="sign"><span>توقيع المستلم: ____________</span><span>توقيع التاجر: ____________</span></div>
</body>
</html>`;
}
