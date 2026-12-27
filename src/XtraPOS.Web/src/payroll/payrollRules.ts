import type { AckStatus, AllowanceUnit, ArchiveRow, PayrollContent, PayrollCurrent, PayrollDocument, PayrollPayment, PayrollPerson, PaymentKind, StaffJob } from "../api/payroll";
import { stampIn } from "../attendance/attendanceRules";
import { formatDate, shortDate } from "../dateFormat";
import { escapePrintHtml as text } from "../inventory/followUpPrint";

export const money = (value: number) => value.toLocaleString("en-US", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
/** بإشارة الناقص قبل الرقم مهما كان اتجاه السطر. */
export const signedMoney = (value: number) => `\u200e${value < 0 ? "-" : ""}${money(Math.abs(value))}`;
export const shekel = (value: number) => `${signedMoney(value)} ₪`;

export const METHOD_TEXT = { Cash: "نقداً", Bank: "تحويل بنكي" } as const;
export const PAYMENT_TEXT: Record<PaymentKind, string> = { Wage: "دفعة مستحقات", Advance: "سلفة", Bonus: "مكافأة", Overtime: "عمل إضافي", Repay: "سداد سلفة" };
export const ACK_TEXT: Record<AckStatus, string> = {
  None: "", Pending: "بانتظار التوقيع", Signed: "موثق إلكترونياً", Declined: "رفض التوقيع", Objection: "عليه اعتراض", Paper: "إثبات ورقي", Cancelled: "ملغى",
};

/** بنود يضيفها المسؤول بيده. نقص الجرار يأتي من «أخطاء الموظفين» وحدها. */
export const ITEM_KINDS: { kind: string; label: string; adds: boolean }[] = [
  { kind: "Bonus", label: "مكافأة", adds: true },
  { kind: "ExtraWork", label: "عمل إضافي", adds: true },
  { kind: "Incentive", label: "حافز أو عمولة", adds: true },
  { kind: "Refund", label: "إرجاع مبلغ", adds: true },
  { kind: "Opening", label: "مستحق سابق قبل بدء النظام", adds: true },
  { kind: "EndOfService", label: "مكافأة نهاية خدمة", adds: true },
  { kind: "Absence", label: "غياب أو تأخير", adds: false },
  { kind: "Deduction", label: "خصم آخر", adds: false },
];

export const ALLOWANCE_UNITS: { unit: AllowanceUnit; label: string }[] = [
  { unit: "Fixed", label: "₪ في الشهر" }, { unit: "Percent", label: "% من الراتب الشهري" }, { unit: "Yearly", label: "₪ عن كل سنة خدمة" },
];
export const allowanceText = (amount: number, unit: AllowanceUnit | null | undefined) => (unit === "Percent" ? `${amount}% من الراتب` : unit === "Yearly" ? `${shekel(amount)} عن كل سنة خدمة` : shekel(amount));

export const LOG_TEXT: Record<string, string> = {
  SlipApproved: "اعتماد قسيمة", SlipCancelled: "إلغاء قسيمة", PaymentCreated: "تسجيل دفعة", PaymentConfirmed: "تأكيد دفعة", PaymentReversed: "عكس دفعة", PaymentFromDrawer: "صرف من شاشة النفقات",
  ItemAdded: "إضافة بند", ItemApproved: "اعتماد بند", ItemCancelled: "إلغاء بند", ShortageRequested: "طلب خصم نقص جرار", OpeningAdvance: "سلفة سابقة", AdvancePlanned: "تعديل سداد سلفة", AdvanceRepaid: "سداد سلفة",
  JobSaved: "تعديل بيانات عمل", AllowanceAdded: "إضافة علاوة", AllowanceEnded: "إنهاء علاوة", LeaveAdded: "إضافة إجازة", LeaveCancelled: "إلغاء إجازة", DayExcused: "قبول عذر", ExcuseRemoved: "إلغاء عذر", SettingsSaved: "تعديل الإعدادات",
  ReceiptSigned: "توقيع سند", SignRefused: "توقيع مرفوض", SignDeclined: "رفض التوقيع", Objection: "اعتراض", ObjectionAnswered: "رد على اعتراض", SignLinkCreated: "رمز توقيع", PaperReceipt: "إثبات ورقي", DocumentVerified: "إعادة تحقق",
};

export function rateText(type: string | null | undefined, rate: number | null | undefined): string {
  if (!type) return "طبيعة عمله غير محددة";
  if (type === "None") return "بلا راتب";
  return `${(rate ?? 0).toLocaleString("en-US", { maximumFractionDigits: 2 })} ₪ ${type === "Monthly" ? "شهرياً" : type === "Daily" ? "لليوم" : "للساعة"}`;
}

export function periodText(from: string, to: string): string {
  return from === to ? formatDate(from) : `${from.slice(0, 4) === to.slice(0, 4) ? shortDate(from) : formatDate(from)} – ${formatDate(to)}`;
}

/** تُعتمد دفعة واحدة بلا مراجعة فردية: حان موعدها، ولا استثناء فيها، وليست لمن يعتمد. */
export const isClean = (person: PayrollPerson, me: string) => person.id !== me && person.draft.ready && person.draft.due && person.problems.length === 0;

export type PayState = "review" | "ready" | "running" | "unpaid" | "clear";

export function stateOf(person: PayrollPerson): { state: PayState; text: string } {
  if (person.problems.length > 0) return { state: "review", text: "يحتاج مراجعة" };
  if (person.draft.ready && person.draft.due) return { state: "ready", text: "جاهز للاعتماد" };
  if (person.unpaid > 0) return { state: "unpaid", text: "معتمد غير مدفوع" };
  if (person.draft.ready) return { state: "running", text: "يتراكم" };
  return { state: "clear", text: "لا مستحق" };
}

export function archiveState(row: ArchiveRow): string {
  if (row.kind === "Receipt") return row.status === "Reversed" ? "معكوسة" : row.ack === "Pending" ? "مدفوع بانتظار التوقيع" : ACK_TEXT[row.ack];
  if (row.status === "Cancelled") return "ملغاة";
  return row.paid <= 0 ? "معتمدة غير مدفوعة" : row.paid < row.amount ? `مدفوع منها ${money(row.paid)}` : "مدفوعة";
}

/** حقول المستند كما صدر، للعرض والطباعة معاً حتى لا يختلفا. */
export function documentFacts(content: PayrollContent): [string, string][] {
  const facts: [string, string][] = [
    ["الموظف", content.employeeName + (content.employeeNumber ? ` (${content.employeeNumber})` : "")],
    ...(content.jobTitle ? [["المسمى الوظيفي", content.jobTitle] as [string, string]] : []),
    ["تاريخ الإصدار", formatDate(content.issuedOn)],
  ];
  if (content.type === "Slip") {
    facts.push(["الفترة", periodText(content.from ?? "", content.to ?? "")], ["طبيعة العمل", rateText(content.payType, content.rate)], ["اعتمدها", content.issuedBy]);
  } else {
    facts.push(["عن", PAYMENT_TEXT[content.kind ?? "Wage"]], ["طريقة الدفع", METHOD_TEXT[content.method ?? "Cash"] + (content.reference ? `، مرجع ${content.reference}` : "")], ["سجّلها", content.issuedBy]);
  }
  return facts;
}

export const documentTitle = (content: PayrollContent) => `${content.type === "Slip" ? "قسيمة مستحقات" : "سند استلام"} رقم ${content.number}`;

/** سطر الحالة تحت المستند. لا يقول «موقّع» إلا لتوقيع بصمة محفوظ. */
export function documentState(document: PayrollDocument): string {
  const at = document.ackAt ? stampIn(document.ackAt, document.timeZone) : "";
  if (document.status === "Cancelled") return "قسيمة ملغاة.";
  if (document.status === "Reversed") return `عُكست هذه الدفعة.${document.ack === "Signed" ? ` كان الموظف قد وقّع استلامها في ${at}.` : ""}`;
  switch (document.ack) {
    case "Signed": return `موثق إلكترونياً ببصمة الموظف (Passkey) في ${at}.`;
    case "Paper": return `استلام موثق بورقة موقعة، لا بالبصمة: ${document.ackNote ?? ""} (سجّله ${document.ackBy ?? "—"}).`;
    case "Pending": return "مدفوع بانتظار توقيع الموظف.";
    case "Declined": return `رفض الموظف التوقيع: ${document.ackNote ?? ""}`;
    case "Objection": return `اعترض الموظف: ${document.ackNote ?? ""}`;
    default: return "";
  }
}

export function documentPrintHtml(document: PayrollDocument): string {
  const { content } = document;
  const lines = content.type === "Slip"
    ? (content.lines ?? []).map((line) => [line.label, line.quantity == null ? "" : String(Math.round(line.quantity * 100) / 100), line.rate == null ? "" : money(line.rate), signedMoney(line.amount)])
    : (content.covers ?? []).map((part) => [`قسيمة رقم ${part.slipNumber}`, periodText(part.from, part.to), money(part.amount), money(part.remaining)]);
  const heads = content.type === "Slip" ? ["البيان", "العدد", "السعر", "المبلغ (₪)"] : ["القسيمة", "الفترة", "المدفوع منها", "الباقي بعدها"];
  const totals: [string, string][] = content.type === "Slip"
    ? [["الإجمالي", shekel(content.gross ?? 0)], ["الخصميات والسلف", shekel(content.deductions ?? 0)], ["الصافي المستحق", shekel(content.net ?? 0)], ["متبقٍ من قسائم سابقة", shekel(content.previousUnpaid ?? 0)], ["الباقي على السلف", shekel(content.advancesLeft ?? 0)]]
    : [["المبلغ المستلم", shekel(content.amount ?? 0)]];
  const state = documentState(document);
  return `<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width,initial-scale=1" />
<title>${text(documentTitle(content))}</title>
<style>
@page { size: A4; margin: 14mm; }
body { max-width: 760px; margin: 0 auto; padding: 16px; font-family: Cairo, Tajawal, "Segoe UI", Tahoma, sans-serif; color: #1b2f4b; }
header { display: flex; justify-content: space-between; align-items: baseline; gap: 16px; border-bottom: 3px solid #0b3f6b; padding-bottom: 8px; }
h1 { margin: 0; font-size: 21px; } header b { font-size: 17px; }
dl { display: grid; grid-template-columns: 1fr 1fr; gap: 6px 24px; margin: 14px 0; } dl div { display: flex; gap: 8px; } dt { color: #5c6d7c; } dd { margin: 0; font-weight: 700; }
table { width: 100%; border-collapse: collapse; font-size: 14px; } th { padding: 8px; background: #0b3f6b; color: #fff; text-align: right; } td { padding: 8px; border-bottom: 1px solid #d4dce6; }
.totals { margin: 12px 0; } .totals div { display: flex; justify-content: space-between; padding: 6px 8px; } .totals .main { border-radius: 8px; background: #e8f1fc; font-size: 18px; font-weight: 800; }
.ack { padding: 12px; border: 1px solid #0b3f6b; border-radius: 8px; line-height: 1.8; } .paper { display: flex; justify-content: space-between; margin-top: 36px; }
footer { margin-top: 18px; color: #5c6d7c; font-size: 11px; overflow-wrap: anywhere; } footer span { direction: ltr; unicode-bidi: embed; }
button { margin-bottom: 12px; padding: 10px 18px; border: 0; border-radius: 8px; background: #0b6bcb; color: #fff; font: inherit; font-weight: 700; }
@media print { button { display: none; } body { padding: 0; } * { print-color-adjust: exact; -webkit-print-color-adjust: exact; } }
</style>
</head>
<body>
<button type="button" onclick="window.print()">طباعة / حفظ PDF</button>
<header><h1>${text(documentTitle(content))}</h1><b>${text(content.company)}</b></header>
<dl>${documentFacts(content).map(([label, value]) => `<div><dt>${text(label)}:</dt><dd>${text(value)}</dd></div>`).join("")}</dl>
${lines.length ? `<table><thead><tr>${heads.map((head) => `<th>${text(head)}</th>`).join("")}</tr></thead><tbody>${lines.map((line) => `<tr>${line.map((cell) => `<td>${text(cell)}</td>`).join("")}</tr>`).join("")}</tbody></table>` : ""}
<div class="totals">${totals.map(([label, value], index) => `<div class="${index === (content.type === "Slip" ? 2 : 0) ? "main" : ""}"><span>${text(label)}</span><span>${text(value)}</span></div>`).join("")}</div>
${content.ackText ? `<p class="ack">${text(content.ackText)}</p>` : ""}
${state ? `<p><b>${text(state)}</b></p>` : ""}
${content.type === "Receipt" && document.ack !== "Signed" && document.status !== "Reversed" ? `<div class="paper"><span>توقيع الموظف: ........................</span><span>التاريخ: ....................</span></div>` : ""}
<footer>إصدار ${content.version} · <span>SHA-256 ${text(document.hash)}</span></footer>
</body>
</html>`;
}

/** كشف الرواتب، وكشف البنك (المعتمد غير المدفوع مع حسابات الموظفين). */
export function payrollReport(current: PayrollCurrent, bank?: (StaffJob & { employeeId: string })[]) {
  const meta = [`حتى ${formatDate(current.through)}`];
  if (bank) {
    const rows = current.people.filter((person) => person.unpaid > 0).map((person) => {
      const job = bank.find((entry) => entry.employeeId === person.id);
      return [person.number ?? "", person.name, job?.bankName ?? "", job?.bankAccount ?? "", String(person.unpaid)];
    });
    return { title: "كشف الدفع البنكي", meta, headers: ["رقم الموظف", "الموظف", "البنك", "رقم الحساب", "المبلغ"], rows };
  }
  return {
    title: "كشف الرواتب والمستحقات",
    meta,
    headers: ["رقم الموظف", "الموظف", "طبيعة العمل", "من", "إلى", "الساعات", "الإجمالي", "الخصميات والسلف", "صافي غير معتمد", "معتمد غير مدفوع", "الباقي على السلف", "الحالة"],
    rows: current.people.map((person) => [
      person.number ?? "", person.name, rateText(person.payType, person.rate), ...(person.draft.lines.length ? [formatDate(person.draft.from), formatDate(person.draft.to)] : ["", ""]), String(person.draft.hours), String(person.draft.gross), String(person.draft.deductions),
      String(person.draft.net), String(person.unpaid), String(person.advances), stateOf(person).text,
    ]),
  };
}

/** مستندات تنتظر توقيع هذا الموظف. */
export const toSign = (payments: PayrollPayment[]) => payments.filter((payment) => payment.status === "Confirmed" && payment.ack === "Pending" && payment.documentId);
