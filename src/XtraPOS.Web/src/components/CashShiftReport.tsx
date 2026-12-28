import { useEffect, useState } from "react";
import { deviceHeaders } from "../api/client";
import { createDeviceSettingsClient } from "../api/deviceSettings";
import { formatDateTime } from "../dateFormat";
import { printReceiptHtml, readReceiptConfig, type PaperWidth } from "../pos/receiptPrinter";
import type { DeviceSession } from "../types/setup";
import { WaitingText } from "./Waiting";

/** نوع الجرد يختاره الموظف عند البدء (طلب المالك 16 ديسمبر 2026). */
export type CountType = "ShiftReceive" | "ShiftEnd" | "Periodic";

export const COUNT_TYPES: { value: CountType; label: string; hint: string }[] = [
  { value: "ShiftReceive", label: "استلام شيفت", hint: "تستلم الجرار من الموظف السابق ويُسجَّل المبلغ المستلم." },
  { value: "ShiftEnd", label: "إنهاء شيفت", hint: "تسلّم الجرار في آخر الشيفت ويصدر تقرير الشيفت." },
  { value: "Periodic", label: "جرد طبيعي دوري", hint: "جرد أثناء الشيفت للتأكد من الجرار." },
];

export function countTypeLabel(type: string | null | undefined) {
  return COUNT_TYPES.find((item) => item.value === type)?.label ?? "جرد طبيعي دوري";
}

export function isShiftType(type: string | null | undefined) {
  return type === "ShiftReceive" || type === "ShiftEnd";
}

export interface ShiftPeriodicCount {
  countId: string;
  countedAt: string;
  cashier: string;
  counted: number;
  expected: number;
  difference: number;
  status: string;
  justification: string | null;
}

export interface ShiftReport {
  countId: string;
  countType: CountType;
  countTypeLabel: string;
  cashier: string;
  branchName: string;
  stationNumber: number;
  stationName: string;
  countedAt: string;
  attempt: number;
  counted: number;
  cardAmount: number;
  deferredAmount: number;
  expected: number;
  difference: number;
  status: "Matched" | "Shortage" | "Surplus";
  justification: string | null;
  decision: string | null;
  startType: "ShiftReceive" | "ShiftEnd" | "SessionOpen";
  startAt: string | null;
  startCashier: string | null;
  openingAmount: number;
  salesCount: number;
  cashSales: number;
  cardSales: number;
  creditSales: number;
  otherSales: number;
  totalSales: number;
  collections: number;
  expenses: number;
  /** دفعات التجار النقدية من الجرار، منفصلة عن النفقات. */
  supplierPayments?: number;
  budgets: number;
  transfersIn: number;
  transfersOut: number;
  /** الوصولات داخل المبالغ أعلاه، للعلم فقط. */
  budgetsReceipts?: number;
  transfersInReceipts?: number;
  transfersOutReceipts?: number;
  periodicCounts: ShiftPeriodicCount[];
  periodicShortage: number;
  periodicSurplus: number;
}

export async function fetchShiftReport(session: DeviceSession, countId: string): Promise<ShiftReport> {
  const response = await fetch(`/api/cash-drawer/counts/${countId}/shift-report`, { headers: deviceHeaders(session) });
  const payload = await response.json().catch(() => null) as (ShiftReport & { message?: string }) | null;
  if (!response.ok || !payload || !payload.countId) {
    throw new Error(payload?.message || `تعذر قراءة تقرير الشيفت (رمز ${response.status}).`);
  }
  return payload;
}

function money(value: number) {
  return Number(value).toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
}

/** المبلغ مع «منها وصولات» للعلم فقط (المجموع هو الذي يُطابق في الجرد). */
export function withReceipts(total: number, receipts?: number) {
  const part = Math.abs(receipts ?? 0);
  return part > 0 ? `₪ ${money(total)} (منها وصولات ₪ ${money(part)})` : `₪ ${money(total)}`;
}

function statusText(status: string) {
  return status === "Matched" ? "مطابق" : status === "Shortage" ? "نقص" : "زيادة";
}

function differenceText(status: string, difference: number) {
  return status === "Matched" ? "مطابق" : `${statusText(status)} ${money(Math.abs(difference))}`;
}

function startLabel(report: ShiftReport) {
  if (report.countType === "ShiftReceive") return "سلّمه (آخر إنهاء شيفت)";
  if (report.startType === "ShiftReceive") return "قيمة الجرار عند الاستلام";
  if (report.startType === "ShiftEnd") return "قيمة الجرار عند نهاية الشيفت السابق";
  return "رصيد فتح الجرار";
}

export interface ReportRow {
  label: string;
  value: string;
  tone?: "short" | "over" | "match" | "strong";
}

export interface ReportSection {
  title: string;
  rows: ReportRow[];
}

/** أقسام التقرير نفسها للعرض على الشاشة وللوصل المطبوع. */
export function shiftReportSections(report: ShiftReport): ReportSection[] {
  const tone = report.status === "Shortage" ? "short" : report.status === "Surplus" ? "over" : "match";
  const header: ReportSection = {
    title: report.countTypeLabel || countTypeLabel(report.countType),
    rows: [
      { label: "الفرع", value: report.branchName },
      { label: "النقطة", value: `${report.stationNumber} ${report.stationName}` },
      { label: "الموظف", value: report.cashier },
      { label: "الوقت", value: formatDateTime(report.countedAt) },
    ],
  };
  const start: ReportSection = {
    title: report.countType === "ShiftReceive" ? "الشيفت السابق" : "بداية الشيفت",
    rows: report.startAt
      ? [
        { label: "من", value: `${report.startCashier ?? "—"} — ${formatDateTime(report.startAt)}` },
        { label: startLabel(report), value: `₪ ${money(report.openingAmount)}`, tone: "strong" },
      ]
      : [{ label: startLabel(report), value: `₪ ${money(report.openingAmount)}` }],
  };
  const result: ReportSection = {
    title: report.countType === "ShiftReceive" ? "الاستلام" : "نهاية الشيفت",
    rows: [
      { label: report.countType === "ShiftReceive" ? "المفترض أن يُستلم" : "المفترض في الجرار", value: `₪ ${money(report.expected)}` },
      { label: report.countType === "ShiftReceive" ? "المبلغ المستلم (المعدود)" : "المعدود", value: `₪ ${money(report.counted)}`, tone: "strong" },
      ...(report.deferredAmount ? [{ label: "منه مؤجل (ورقي)", value: `₪ ${money(report.deferredAmount)}` }] : []),
      ...(report.cardAmount ? [{ label: "منه بطاقات ووصولات", value: `₪ ${money(report.cardAmount)}` }] : []),
      { label: "النتيجة", value: differenceText(report.status, report.difference), tone },
      ...(report.status !== "Matched" ? [{ label: "التبرير", value: report.justification || "بدون تبرير" }] : []),
    ],
  };
  if (report.countType === "ShiftReceive") return [header, start, result];

  const sales: ReportSection = {
    title: `المبيعات (${report.salesCount} فاتورة)`,
    rows: [
      { label: "نقداً", value: `₪ ${money(report.cashSales)}` },
      { label: "بطاقة", value: `₪ ${money(report.cardSales)}` },
      { label: "آجل", value: `₪ ${money(report.creditSales)}` },
      ...(report.otherSales ? [{ label: "أخرى", value: `₪ ${money(report.otherSales)}` }] : []),
      { label: "مجموع المبيعات", value: `₪ ${money(report.totalSales)}`, tone: "strong" },
    ],
  };
  const movements: ReportSection = {
    title: "حركات الجرار",
    rows: [
      ...(report.collections ? [{ label: "تحصيل ديون نقداً", value: `₪ ${money(report.collections)}` }] : []),
      { label: "النفقات", value: `₪ ${money(report.expenses)}` },
      ...(report.supplierPayments ? [{ label: "دفعات التجار", value: `₪ ${money(report.supplierPayments)}` }] : []),
      { label: "الميزانيات", value: withReceipts(report.budgets, report.budgetsReceipts) },
      { label: "تحويلات مرسلة", value: withReceipts(report.transfersOut, report.transfersOutReceipts) },
      { label: "تحويلات مستلمة", value: withReceipts(report.transfersIn, report.transfersInReceipts) },
    ],
  };
  const periodic: ReportSection = {
    title: `الجرود الدورية خلال الشيفت (${report.periodicCounts.length})`,
    rows: report.periodicCounts.length === 0
      ? [{ label: "لا توجد جرود دورية", value: "—" }]
      : [
        ...report.periodicCounts.map((count) => ({
          label: `${formatDateTime(count.countedAt)} — ${count.cashier}`,
          value: differenceText(count.status, count.difference),
          tone: (count.status === "Shortage" ? "short" : count.status === "Surplus" ? "over" : "match") as ReportRow["tone"],
        })),
        { label: "مجموع النقص", value: `₪ ${money(report.periodicShortage)}`, tone: report.periodicShortage ? "short" : undefined },
        { label: "مجموع الزيادة", value: `₪ ${money(report.periodicSurplus)}`, tone: report.periodicSurplus ? "over" : undefined },
      ],
  };
  return [header, start, sales, movements, periodic, result];
}

function escapeHtml(value: string) {
  return value.replace(/[&<>"']/g, (char) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;", "'": "&#39;" })[char] ?? char);
}

/** وصل التقرير بعرض ورق الطابعة (80 أو 58 ملم). */
export function buildShiftReportHtml(report: ShiftReport, paperWidth: PaperWidth): string {
  const width = paperWidth === "58" ? 58 : 80;
  const font = paperWidth === "58" ? 11 : 12.5;
  const sections = shiftReportSections(report).map((section, index) => `
${index === 0 ? `<h1>تقرير ${escapeHtml(section.title)}</h1>` : `<h2>${escapeHtml(section.title)}</h2>`}
${section.rows.map((row) => `<div class="row${row.tone === "strong" ? " strong" : ""}"><span>${escapeHtml(row.label)}</span><span>${escapeHtml(row.value)}</span></div>`).join("")}
<hr>`).join("");
  return `<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8">
<title>تقرير الشيفت</title>
<style>
@page { size: ${width}mm auto; margin: 0; }
* { box-sizing: border-box; }
html, body { margin: 0; padding: 0; background: #fff; color: #000; }
body { width: ${width}mm; padding: 2mm 3mm; font: ${font}px/1.35 Tahoma, Arial, sans-serif; }
h1 { margin: 0 0 4px; font-size: ${font + 3}px; text-align: center; }
h2 { margin: 2px 0; font-size: ${font + 1}px; }
.row { display: flex; justify-content: space-between; gap: 6px; }
.row span:last-child { text-align: left; white-space: nowrap; }
.strong { font-weight: 700; }
hr { border: 0; border-top: 1px dashed #000; margin: 4px 0; }
.foot { text-align: center; margin-top: 4px; }
</style>
</head>
<body>
${sections}
<div class="foot">توقيع الموظف: ................</div>
</body>
</html>`;
}

async function paperWidth(session: DeviceSession): Promise<PaperWidth> {
  try {
    return readReceiptConfig((await createDeviceSettingsClient(session).current()).settings).paperWidth;
  } catch {
    return "80";
  }
}

/** يطبع تقرير الشيفت وصلاً على طابعة الجهاز. */
export async function printShiftReport(session: DeviceSession, countId: string, report?: ShiftReport): Promise<string> {
  try {
    const data = report ?? await fetchShiftReport(session, countId);
    return printReceiptHtml(buildShiftReportHtml(data, await paperWidth(session))) ? "" : "تعذرت طباعة التقرير.";
  } catch (error) {
    return error instanceof Error ? error.message : "تعذرت طباعة التقرير.";
  }
}

/** استعراض التقرير على الشاشة مع زر طباعة. */
export function ShiftReportDialog({ session, countId, onClose }: { session: DeviceSession; countId: string; onClose: () => void }) {
  const [report, setReport] = useState<ShiftReport | null>(null);
  const [message, setMessage] = useState("");
  const [printing, setPrinting] = useState(false);

  useEffect(() => {
    let alive = true;
    fetchShiftReport(session, countId)
      .then((value) => { if (alive) setReport(value); })
      .catch((error: Error) => { if (alive) setMessage(error.message); });
    return () => { alive = false; };
  }, [session, countId]);

  async function print() {
    setPrinting(true);
    setMessage(await printShiftReport(session, countId, report ?? undefined));
    setPrinting(false);
  }

  return (
    <div className="modal-backdrop cash-transfer-backdrop" role="presentation">
      <div className="modal-card cash-transfer-dialog is-wide shift-report-dialog" role="dialog" aria-modal="true" aria-label="تقرير الشيفت" dir="rtl">
        <header className="cash-transfer-head shift-report-head">
          <div>
            <h2>تقرير {report ? report.countTypeLabel : "الشيفت"}</h2>
            {report ? <p>{report.branchName} — {report.stationNumber} {report.stationName}</p> : null}
          </div>
        </header>
        {report ? (
          <div className="shift-report-body">
            {shiftReportSections(report).slice(1).map((section) => (
              <section key={section.title} className="shift-report-section">
                <h3>{section.title}</h3>
                <dl>
                  {section.rows.map((row, index) => (
                    <div key={`${row.label}-${index}`} className={row.tone ? `is-${row.tone}` : undefined}>
                      <dt>{row.label}</dt>
                      <dd>{row.value}</dd>
                    </div>
                  ))}
                </dl>
              </section>
            ))}
            <p className="shift-report-who">{report.cashier} — {formatDateTime(report.countedAt)}</p>
          </div>
        ) : message ? null : <WaitingText>جاري قراءة التقرير…</WaitingText>}
        {message ? <p className="form-error">{message}</p> : null}
        <div className="cash-transfer-actions">
          <button className="ghost-button" type="button" onClick={onClose}>إغلاق</button>
          <button className="primary-button" type="button" disabled={!report || printing} onClick={() => void print()}>طباعة التقرير</button>
        </div>
      </div>
    </div>
  );
}

/** نافذة اختيار نوع الجرد عند بدء الجرد. */
export function CountTypeDialog({
  initial,
  onConfirm,
  onBack,
}: {
  initial: CountType | null;
  onConfirm: (type: CountType) => void;
  onBack: () => void;
}) {
  const [chosen, setChosen] = useState<CountType | null>(initial);
  return (
    <div className="modal-backdrop cash-transfer-backdrop" role="presentation">
      <div className="modal-card cash-transfer-dialog count-type-dialog" role="dialog" aria-modal="true" aria-label="نوع الجرد" dir="rtl">
        <header className="cash-transfer-head count-type-head">
          <div>
            <h2>نوع الجرد</h2>
            <p>اختر نوع الجرد قبل البدء.</p>
          </div>
        </header>
        <div className="count-type-options" role="radiogroup" aria-label="نوع الجرد">
          {COUNT_TYPES.map((type) => (
            <button
              key={type.value}
              type="button"
              role="radio"
              aria-checked={chosen === type.value}
              className={chosen === type.value ? "count-type-option is-selected" : "count-type-option"}
              onClick={() => setChosen(type.value)}
              onDoubleClick={() => onConfirm(type.value)}
            >
              <strong>{type.label}</strong>
              <span>{type.hint}</span>
            </button>
          ))}
        </div>
        <div className="cash-transfer-actions">
          <button className="ghost-button" type="button" onClick={onBack}>رجوع</button>
          <button className="primary-button" type="button" disabled={!chosen} onClick={() => chosen && onConfirm(chosen)}>تأكيد</button>
        </div>
      </div>
    </div>
  );
}
