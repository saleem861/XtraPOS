import { escapePrintHtml as text } from "../inventory/followUpPrint";

export interface PrintReport {
  title: string;
  /** سطور تحت العنوان: الفترة والفرع ووقت الإنشاء. */
  meta: string[];
  /** أرقام الملخص فوق الجدول. */
  facts?: [string, string][];
  headers: string[];
  rows: string[][];
  footer?: string[];
}

/** تقرير A4 بزر «طباعة / حفظ PDF» كباقي تقارير النظام. */
export function buildAttendancePrintHtml(report: PrintReport): string {
  const cells = (row: string[], tag: "td" | "th") => row.map((cell) => `<${tag}>${text(cell)}</${tag}>`).join("");
  return `<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>${text(report.title)}</title>
<style>
@page { size: A4 ${report.headers.length > 7 ? "landscape" : "portrait"}; margin: 12mm; }
body { margin: 0; padding: 16px; font-family: Cairo, Tajawal, "Segoe UI", Tahoma, sans-serif; color: #1b2f4b; }
h1 { margin: 0 0 4px; font-size: 20px; }
.meta { color: #5c6d7c; font-size: 13px; }
.facts { display: flex; flex-wrap: wrap; gap: 8px; margin: 12px 0; }
.facts div { padding: 6px 12px; border: 1px solid #d4dce6; border-radius: 8px; font-size: 13px; }
.facts b { display: block; font-size: 16px; }
table { width: 100%; margin-top: 12px; border-collapse: collapse; font-size: 13px; }
thead { display: table-header-group; }
th { padding: 7px 6px; background: #0b3f6b; color: #fff; text-align: right; }
td { padding: 6px; border-bottom: 1px solid #d4dce6; }
tr { break-inside: avoid; }
tfoot td { border-top: 2px solid #0b3f6b; font-weight: 700; }
button { margin-bottom: 12px; padding: 10px 18px; border: 0; border-radius: 8px; background: #0b6bcb; color: #fff; font: inherit; font-weight: 700; }
@media print { button { display: none; } body { padding: 0; } * { print-color-adjust: exact; -webkit-print-color-adjust: exact; } }
</style>
</head>
<body>
<button type="button" onclick="window.print()">طباعة / حفظ PDF</button>
<h1>${text(report.title)}</h1>
${report.meta.map((line) => `<div class="meta">${text(line)}</div>`).join("")}
${report.facts?.length ? `<div class="facts">${report.facts.map(([label, value]) => `<div>${text(label)}<b>${text(value)}</b></div>`).join("")}</div>` : ""}
<table>
<thead><tr>${cells(report.headers, "th")}</tr></thead>
<tbody>${report.rows.length ? report.rows.map((row) => `<tr>${cells(row, "td")}</tr>`).join("") : `<tr><td colspan="${report.headers.length}">لا توجد بيانات.</td></tr>`}</tbody>
${report.footer ? `<tfoot><tr>${cells(report.footer, "td")}</tr></tfoot>` : ""}
</table>
</body>
</html>`;
}
