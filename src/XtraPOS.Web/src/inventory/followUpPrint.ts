/**
 * «طباعة PDF» في متابعة النواقص و«طلب تزويد بضاعة»، منقولة من النظام القديم
 * (pendingItemsPrint.ts و supplyRequestPrint.ts في inventory.sharbelfashion.com):
 * صفحة HTML في نافذة جديدة بزر «طباعة / حفظ PDF»، ومنها يحفظ المتصفح الملف PDF.
 */

export const FOLLOW_UP_PRINT_BRAND = "VellPOS Inventory";
export const FOLLOW_UP_PRINT_TITLE = "تقرير معالجة النواقص";
export const FOLLOW_UP_PRINT_EMPTY = "لا توجد أصناف ضمن الفلاتر المحددة";
export const PRINT_FAILURE = "تعذر إنشاء التقرير";
export const SUPPLY_REQUEST_PDF_TITLE = "طلب تزويد بضاعة";

const ZEBRA_ODD = "#E7EDF4";
const ZEBRA_EVEN = "#FFFFFF";
const HEADER_BG = "#1B365D";
const HEADER_TEXT = "#FFFFFF";
const BORDER = "#D4DCE6";

export function escapePrintHtml(value: string): string {
  return value.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;").replaceAll('"', "&quot;");
}

export interface FollowUpPrintTable {
  tabTitle: string;
  columns: string[];
  rows: string[][];
  /** سطور الفلاتر: من تاريخ، إلى تاريخ، بحث، من/إلى الفرع. */
  filters: string[];
  generatedAt: string;
}

export function buildFollowUpPrintHtml(table: FollowUpPrintTable): string {
  const empty = table.rows.length === 0;
  const filterHtml = table.filters.map((line) => `<div class="meta">${escapePrintHtml(line)}</div>`).join("");
  const headerCells = table.columns.map((column) => `<th>${escapePrintHtml(column)}</th>`).join("");
  const body = empty
    ? `<tr class="empty-row"><td colspan="${table.columns.length}">${escapePrintHtml(FOLLOW_UP_PRINT_EMPTY)}</td></tr>`
    : table.rows
        .map((cells, index) => {
          const zebra = index % 2 === 0 ? ZEBRA_ODD : ZEBRA_EVEN;
          const tds = cells
            .map((cell, cellIndex) => {
              const numeric = cellIndex > 1 && /^-?\d+(\.\d+)?$/.test(cell);
              return `<td class="${numeric ? "num" : "text"}" style="background:${zebra}">${escapePrintHtml(cell)}</td>`;
            })
            .join("");
          return `<tr>${tds}</tr>`;
        })
        .join("");

  return `<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width,initial-scale=1" />
  <title>${escapePrintHtml(`${FOLLOW_UP_PRINT_BRAND} — ${table.tabTitle}`)}</title>
  <style>
    @page {
      size: A4;
      margin: 14mm 12mm 18mm 12mm;
      @bottom-center {
        content: "صفحة " counter(page) " من " counter(pages);
        font-size: 9px;
        color: #7A8694;
        font-family: "Segoe UI", Tahoma, Arial, sans-serif;
      }
    }
    * { box-sizing: border-box; }
    html, body {
      direction: rtl;
      text-align: right;
      margin: 0;
      padding: 0;
      color: #122033;
      background: #fff;
      font-family: "Segoe UI", Tahoma, "Noto Naskh Arabic", Arial, sans-serif;
      -webkit-print-color-adjust: exact !important;
      print-color-adjust: exact !important;
    }
    table, thead, tbody, tr, th, td {
      -webkit-print-color-adjust: exact !important;
      print-color-adjust: exact !important;
    }
    .toolbar { display: flex; justify-content: flex-start; gap: 8px; padding: 12px 16px; background: #0B1D36; }
    .toolbar button {
      min-height: 40px; border: 0; border-radius: 10px; padding: 0 14px;
      background: #ffffff; color: #0B1D36; font: inherit; font-weight: 800; cursor: pointer;
    }
    .page { padding: 16px 22px 24px; }
    h1, h2, h3, p, div, th, td { direction: rtl; }
    .report-head { margin: 0 0 10px; }
    .brand { margin: 0; font-size: 11px; letter-spacing: 0.06em; color: #1B365D; font-weight: 700; }
    .title { margin: 3px 0 0; font-size: 20px; line-height: 1.25; font-weight: 800; color: #0F243F; }
    .tab { margin: 3px 0 8px; font-size: 14px; line-height: 1.3; font-weight: 700; color: #1B365D; }
    .meta-block { margin: 0; }
    .meta { margin: 1px 0; font-size: 11px; line-height: 1.45; color: #4A5868; font-weight: 400; }
    .divider { border: 0; border-top: 1px solid #C5D0DC; margin: 10px 0 12px; }
    table { width: 100%; border-collapse: collapse; margin-top: 0; table-layout: fixed; }
    thead { display: table-header-group; }
    tfoot { display: table-footer-group; }
    th, td {
      border: 1px solid ${BORDER}; padding: 8px 9px; font-size: 11px; line-height: 1.35;
      vertical-align: middle; word-wrap: break-word; overflow-wrap: break-word;
    }
    th {
      background: ${HEADER_BG} !important; color: ${HEADER_TEXT} !important; font-weight: 800; font-size: 12px;
      text-align: right; vertical-align: middle; border-color: #2C4A72; letter-spacing: 0.01em;
    }
    tbody tr:nth-child(odd) td { background: ${ZEBRA_ODD} !important; }
    tbody tr:nth-child(even) td { background: ${ZEBRA_EVEN} !important; }
    td { font-weight: 400; color: #1A2A3A; }
    td.text { text-align: right; }
    td.num { text-align: center; font-variant-numeric: tabular-nums; }
    tr { page-break-inside: avoid; break-inside: avoid; }
    .empty-row td { text-align: center; padding: 24px 12px; font-size: 13px; background: ${ZEBRA_ODD} !important; }
    .footer {
      margin-top: 14px; padding-top: 6px; border-top: 1px solid #D8E0E8; font-size: 9px; color: #7A8694;
      font-weight: 400; display: flex; justify-content: space-between;
    }
    /* على شاشة الموبايل: الجدول بعرضه ويتمرر أفقياً بدل تكسير الكلمات؛ الطباعة A4 كما هي. */
    @media screen and (max-width: 700px) {
      .table-wrap { overflow-x: auto; }
      .table-wrap table { min-width: 680px; }
    }
    @media print {
      .toolbar { display: none; }
      .page { padding: 0 0 16px; }
      a { color: inherit; text-decoration: none; }
      th { background: ${HEADER_BG} !important; color: ${HEADER_TEXT} !important; border-bottom: 2px solid ${HEADER_BG}; }
      tbody tr:nth-child(odd) td { background: ${ZEBRA_ODD} !important; }
      tbody tr:nth-child(even) td { background: ${ZEBRA_EVEN} !important; }
    }
  </style>
</head>
<body>
  <div class="toolbar">
    <button type="button" onclick="window.print()">طباعة / حفظ PDF</button>
  </div>
  <div class="page">
    <header class="report-head">
      <p class="brand">${escapePrintHtml(FOLLOW_UP_PRINT_BRAND)}</p>
      <h1 class="title">${escapePrintHtml(FOLLOW_UP_PRINT_TITLE)}</h1>
      <h2 class="tab">${escapePrintHtml(table.tabTitle)}</h2>
      <div class="meta-block">
        <div class="meta">تاريخ ووقت إنشاء التقرير: ${escapePrintHtml(table.generatedAt)}</div>
        ${filterHtml}
        <div class="meta">عدد الأصناف: ${table.rows.length}</div>
      </div>
    </header>
    <hr class="divider" />
    <div class="table-wrap">
      <table>
        <thead><tr>${headerCells}</tr></thead>
        <tbody>${body}</tbody>
      </table>
    </div>
    <div class="footer">
      <span>${escapePrintHtml(FOLLOW_UP_PRINT_BRAND)}</span>
      <span>${escapePrintHtml(table.generatedAt)}</span>
    </div>
  </div>
</body>
</html>`;
}

/** «طلب تزويد بضاعة» كالقديم: التاجر، وقت الإحالة، الأصناف، عدد الأصناف، إجمالي الكمية. */
export function buildSupplyRequestPrintHtml(detail: {
  requestNumber: string;
  supplierName: string;
  referralTime: string;
  items: { itemNumber: string; itemName: string | null; quantity: string; amount: number }[];
}): string {
  const rows = detail.items
    .map((item) => `<tr>
        <td>${escapePrintHtml(item.itemNumber)}</td>
        <td>${escapePrintHtml(item.itemName || "")}</td>
        <td class="num">${escapePrintHtml(item.quantity)}</td>
      </tr>`)
    .join("");
  const total = detail.items.reduce((sum, item) => sum + item.amount, 0);
  return `<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>${escapePrintHtml(`${SUPPLY_REQUEST_PDF_TITLE} ${detail.requestNumber}`)}</title>
<style>
  @page { size: A4; margin: 16mm; }
  body { font-family: Tahoma, Arial, sans-serif; color: #10233f; direction: rtl; }
  h1 { text-align: center; font-size: 22px; }
  .meta { margin: 4px 0; font-size: 16px; }
  table { width: 100%; border-collapse: collapse; margin-top: 16px; }
  th, td { border: 1px solid #9aa8b8; padding: 8px; text-align: right; }
  th { background: #e8eef5; }
  .num { text-align: center; }
  .footer { margin-top: 16px; font-weight: 700; }
  button { margin-bottom: 12px; }
  @media print { button { display: none; } }
</style>
</head>
<body>
<button type="button" onclick="window.print()">طباعة / حفظ PDF</button>
<h1>${escapePrintHtml(SUPPLY_REQUEST_PDF_TITLE)}</h1>
<div class="meta">رقم الطلب: ${escapePrintHtml(detail.requestNumber)}</div>
<div class="meta">التاجر: ${escapePrintHtml(detail.supplierName)}</div>
<div class="meta">وقت الإحالة: ${escapePrintHtml(detail.referralTime)}</div>
<table>
<thead><tr><th>رقم الصنف</th><th>اسم الصنف</th><th>الكمية المطلوبة</th></tr></thead>
<tbody>${rows}</tbody>
</table>
<div class="footer">عدد الأصناف: ${detail.items.length}</div>
<div class="footer">إجمالي الكمية: ${Number.isInteger(total) ? total : Number(total.toFixed(3))}</div>
</body>
</html>`;
}

/**
 * كالقديم: نافذة جديدة فيها التقرير وزر «طباعة / حفظ PDF». يُستدعى داخل النقرة نفسها حتى لا يمنعه المتصفح.
 * إن منع المتصفح النافذة: طباعة مباشرة من إطار مخفي.
 */
export function openPrintHtml(html: string): boolean {
  if (typeof window === "undefined") return false;
  const popup = typeof window.open === "function" ? window.open("", "_blank") : null;
  if (popup) {
    popup.document.open();
    popup.document.write(html);
    popup.document.close();
    return true;
  }
  const frame = document.createElement("iframe");
  frame.style.position = "fixed";
  frame.style.width = "0";
  frame.style.height = "0";
  frame.style.border = "0";
  document.body.appendChild(frame);
  const target = frame.contentWindow;
  if (!target) { frame.remove(); return false; }
  target.document.open();
  target.document.write(html.replace(/<button type="button" onclick="window.print\(\)">[^<]*<\/button>/, ""));
  target.document.close();
  target.focus();
  target.print();
  window.setTimeout(() => frame.remove(), 1000);
  return true;
}
