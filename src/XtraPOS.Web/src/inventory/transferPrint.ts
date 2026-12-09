import { formatDateTime } from "../dateFormat";
import { escapePrintHtml } from "./followUpPrint";

export const TRANSFER_PRINT_TITLE = "تحويل بضاعة";

export interface TransferPrintDocument {
  companyName: string;
  transferNumber: number | null;
  fromBranchName: string;
  toBranchName: string;
  createdAt: string | null;
  statusText: string;
  notes: string;
  userName: string;
  /** مع تأكيد الاستلام بعد الاستلام: عمود «المستلمة». */
  showReceived: boolean;
  lines: { itemNumber: string; itemName: string; quantity: number; received: number | null }[];
}

const qty = (value: number) => value.toLocaleString("en-US", { maximumFractionDigits: 4 });

/**
 * وصل التحويل: «a4» صفحة كاملة، و«receipt» وصل صغير لطابعة الوصولات (80 مم).
 * كميات فقط، بلا تكلفة ولا أسعار، ومكان توقيع المرسِل والمستلِم.
 */
export function buildTransferHtml(transfer: TransferPrintDocument, format: "a4" | "receipt", withPrintButton = true): string {
  const receipt = format === "receipt";
  const total = transfer.lines.reduce((sum, line) => sum + line.quantity, 0);
  const number = transfer.transferNumber === null ? "—" : String(transfer.transferNumber);
  const rows = transfer.lines
    .map((line, index) => receipt
      ? `<tr><td>${escapePrintHtml(line.itemNumber)}<br><small>${escapePrintHtml(line.itemName)}</small></td><td class="num">${escapePrintHtml(qty(line.quantity))}${transfer.showReceived && line.received !== null ? ` / ${escapePrintHtml(qty(line.received))}` : ""}</td></tr>`
      : `<tr>
        <td class="num">${index + 1}</td>
        <td>${escapePrintHtml(line.itemNumber)}</td>
        <td>${escapePrintHtml(line.itemName)}</td>
        <td class="num">${escapePrintHtml(qty(line.quantity))}</td>
        ${transfer.showReceived ? `<td class="num">${line.received === null ? "—" : escapePrintHtml(qty(line.received))}</td>` : ""}
      </tr>`)
    .join("");
  const head = receipt
    ? `<tr><th>الصنف</th><th class="num">${transfer.showReceived ? "الكمية / المستلمة" : "الكمية"}</th></tr>`
    : `<tr><th class="num">#</th><th>رقم الصنف</th><th>اسم الصنف</th><th class="num">الكمية</th>${transfer.showReceived ? '<th class="num">المستلمة</th>' : ""}</tr>`;
  const page = receipt
    ? "@page { size: 80mm auto; margin: 3mm; } body { width: 74mm; font-size: 12px; padding: 4px; } header h1 { font-size: 16px; } table { font-size: 12px; } .meta { grid-template-columns: 1fr; }"
    : "@page { size: A4; margin: 14mm; } body { padding: 12px; } header h1 { font-size: 22px; } table { font-size: 13px; } .meta { grid-template-columns: repeat(2, minmax(0, 1fr)); }";
  const when = transfer.createdAt ? formatDateTime(new Date(transfer.createdAt)) : "—";
  return `<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>${escapePrintHtml(`${TRANSFER_PRINT_TITLE} ${number}`)}</title>
<style>
  ${page}
  body { font-family: Tahoma, Arial, sans-serif; color: #10233f; direction: rtl; margin: 0; }
  header { display: flex; justify-content: space-between; align-items: flex-start; border-bottom: 2px solid #0b3f6b; padding-bottom: 6px; gap: 8px; }
  header h1 { margin: 0; }
  header .company { font-weight: 700; }
  .meta { display: grid; gap: 3px 24px; margin: 10px 0; }
  .meta b { color: #475467; font-weight: 400; }
  table { width: 100%; border-collapse: collapse; margin-top: 6px; }
  th, td { border: 1px solid #9aa8b8; padding: 4px 6px; text-align: right; vertical-align: top; }
  th { background: #e8eef5; }
  .num { text-align: center; direction: ltr; }
  .totals { margin-top: 10px; font-weight: 700; }
  .notes { margin-top: 8px; }
  .sign { display: flex; justify-content: space-between; gap: 12px; margin-top: 32px; }
  button { margin-bottom: 12px; padding: 8px 16px; font: inherit; }
  @media print { button { display: none; } }
</style>
</head>
<body>
${withPrintButton ? '<button type="button" onclick="window.print()">طباعة / حفظ PDF</button>' : ""}
<header>
  <div class="company">${escapePrintHtml(transfer.companyName)}</div>
  <div><h1>${escapePrintHtml(TRANSFER_PRINT_TITLE)}</h1><div>رقم ${escapePrintHtml(number)}</div></div>
</header>
<div class="meta">
  <div><b>من:</b> ${escapePrintHtml(transfer.fromBranchName || "—")}</div>
  <div><b>إلى:</b> ${escapePrintHtml(transfer.toBranchName || "—")}</div>
  <div><b>التاريخ:</b> ${escapePrintHtml(when)}</div>
  <div><b>الحالة:</b> ${escapePrintHtml(transfer.statusText)}</div>
  <div><b>الموظف:</b> ${escapePrintHtml(transfer.userName || "—")}</div>
</div>
<table>
<thead>${head}</thead>
<tbody>${rows}</tbody>
</table>
<div class="totals">عدد الأصناف: ${transfer.lines.length} · مجموع الكميات: ${escapePrintHtml(qty(total))}</div>
${transfer.notes.trim() ? `<div class="notes"><b>ملاحظات:</b> ${escapePrintHtml(transfer.notes)}</div>` : ""}
<div class="sign"><span>توقيع المرسِل: ________</span><span>توقيع المستلِم: ________</span></div>
</body>
</html>`;
}
