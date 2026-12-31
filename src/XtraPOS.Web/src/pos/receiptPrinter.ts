import { deviceHeaders } from "../api/client";
import type { DeviceSession } from "../types/setup";
import {
  CASH_DRAWER_MODE,
  CASH_DRAWER_PAPER_SOURCE,
  CASH_DRAWER_PRINTER,
  RECEIPT_PAPER_SOURCE,
  RECEIPT_PAPER_WIDTH,
  RECEIPT_PRINT_ALWAYS,
  RECEIPT_PRINTER_ENABLED,
  settingChoice,
  settingText,
  settingValue,
  type DeviceSettingValue,
} from "../api/deviceSettings";

/**
 * طابعة الوصولات ودرج النقود لنقطة البيع.
 *
 * الخوارزمية نفسها في نموذج «إعدادات الطباعة» القديم، بطريقة تناسب تطبيق الويب:
 * - لا طابعة: لا طباعة ولا فتح درج.
 * - طابعة + «طباعة دائماً»: عند إتمام البيع يُطبع الوصل ويُقص (يقابل مصدر الورق Cut/Feed).
 * - طابعة دون «طباعة دائماً»: عند إتمام البيع يُفتح الدرج فقط (يقابل مصدر No Cut No Feed).
 * - زر «طباعة وصل» يطبع دائماً، وزر «الجرار» يفتح الدرج.
 *
 * - الوصل يُرسل مباشرة إلى الطابعة المضبوطة عبر برنامج الفرع على مصدر «Cut/Feed» دون نافذة طباعة،
 *   كما في النظام القديم. على جهاز ليس عليه برنامج الفرع يُطبع من المتصفح.
 * - فتح الدرج دون طباعة (الافتراضي، كالقديم): برنامج الفرع على جهاز الكاشير يرسل مستنداً فارغاً
 *   إلى مصدر الورق «No Cut No Feed»، فلا يخرج ورق ويفتح الدرج. المتصفح وحده لا يستطيع ذلك.
 * - بدائل: أمر ESC/POS مباشر عبر منفذ تسلسلي (Web Serial)، أو تركه لتعريف الطابعة مع كل طباعة.
 */

export type PaperWidth = "80" | "58";
export type DrawerMode = "rawKick" | "emptyPrint" | "printer" | "serial" | "none";

export interface ReceiptPrinterConfig {
  enabled: boolean;
  printAlways: boolean;
  paperWidth: PaperWidth;
  drawerMode: DrawerMode;
  /** طابعة أمر الطباعة الفارغ ومصدر ورقها بالاسم. الفارغ يعني «تلقائي». */
  drawerPrinter: string;
  drawerPaperSource: string;
  /** مصدر الورق لطباعة الوصل وقصه (Cut/Feed). الفارغ يعني «تلقائي». */
  receiptPaperSource: string;
}

export const NO_PRINTER: ReceiptPrinterConfig = { enabled: false, printAlways: false, paperWidth: "80", drawerMode: "rawKick", drawerPrinter: "", drawerPaperSource: "", receiptPaperSource: "" };

export function readReceiptConfig(settings: DeviceSettingValue[] | undefined): ReceiptPrinterConfig {
  const width = settingChoice(settings, RECEIPT_PAPER_WIDTH, "80");
  const drawer = settingChoice(settings, CASH_DRAWER_MODE, "rawKick");
  return {
    enabled: settingValue(settings, RECEIPT_PRINTER_ENABLED),
    printAlways: settingValue(settings, RECEIPT_PRINT_ALWAYS),
    paperWidth: width === "58" ? "58" : "80",
    drawerMode: drawer === "serial" || drawer === "none" || drawer === "printer" || drawer === "emptyPrint" ? drawer : "rawKick",
    drawerPrinter: settingText(settings, CASH_DRAWER_PRINTER),
    drawerPaperSource: settingText(settings, CASH_DRAWER_PAPER_SOURCE),
    receiptPaperSource: settingText(settings, RECEIPT_PAPER_SOURCE),
  };
}

export interface PrinterAction {
  /** طباعة الوصل وقصه. */
  print: boolean;
  /** إرسال أمر فتح الدرج دون طباعة (أمر طباعة فارغ أو أمر مباشر). */
  kickDrawer: boolean;
}

/** ماذا يحدث عند إتمام البيع (نقداً أو غير ذلك) بحسب إعدادات النقطة. */
export function saleAction(config: ReceiptPrinterConfig): PrinterAction {
  if (!config.enabled) return { print: false, kickDrawer: false };
  if (config.drawerMode === "emptyPrint") {
    // كالقديم: مع «طباعة دائماً» يفتح الدرج مع الوصل نفسه، ودونها يُرسل الأمر الفارغ فقط.
    return { print: config.printAlways, kickDrawer: !config.printAlways };
  }
  // الأمر المباشر لا يعتمد على تعريف الطابعة، فيُرسل مع كل بيعة (مع الوصل أو دونه).
  return { print: config.printAlways, kickDrawer: config.drawerMode === "serial" || config.drawerMode === "rawKick" };
}

/** زر «الجرار»: يفتح الدرج دون طباعة إن كانت الطريقة تسمح بذلك. */
export function drawerButtonAction(config: ReceiptPrinterConfig): PrinterAction {
  return { print: false, kickDrawer: config.enabled && (config.drawerMode === "serial" || config.drawerMode === "emptyPrint" || config.drawerMode === "rawKick") };
}

/** سطور تشرح ما سيحدث، تُعرض في شاشة القيم الأولية بلغة بسيطة. */
export function describeBehavior(config: ReceiptPrinterConfig): string[] {
  if (!config.enabled) {
    return ["عند إتمام البيع يُحفظ البيع فقط: لا يُطبع وصل ولا يُفتح الدرج."];
  }
  const lines: string[] = [];
  if (config.printAlways) {
    lines.push(`عند إتمام البيع يُطبع وصل بعرض ${config.paperWidth} ملم لكل زبون ويُقص.`);
    if (config.drawerMode === "printer" || config.drawerMode === "emptyPrint") lines.push("يفتح الدرج مع الطباعة إذا كان مفعّلاً في تعريف الطابعة.");
    if (config.drawerMode === "serial" || config.drawerMode === "rawKick") lines.push("ويُرسل أمر فتح الدرج مباشرة إلى الطابعة.");
  } else if (config.drawerMode === "rawKick") {
    lines.push("عند إتمام البيع يُرسل أمر فتح الدرج مباشرة إلى الطابعة، فيُفتح الدرج دون ورق.");
  } else if (config.drawerMode === "emptyPrint") {
    lines.push("عند إتمام البيع يُرسل أمر طباعة فارغ فيُفتح الدرج فقط، ولا يخرج ورق.");
  } else if (config.drawerMode === "serial") {
    lines.push("عند إتمام البيع يُفتح الدرج فقط، ولا يُطبع وصل.");
  } else if (config.drawerMode === "printer") {
    lines.push("عند إتمام البيع لا يُطبع وصل. الدرج المرتبط بتعريف الطابعة لا يفتح إلا مع الطباعة، فاختر «أمر فتح مباشر» ليفتح الدرج دون وصل.");
  } else {
    lines.push("عند إتمام البيع لا يُطبع وصل.");
  }
  lines.push(`زر «إيصال» في شاشة البيع يطبع أصناف البيعة الحالية، وإن كانت السلة فارغة يطبع وصل آخر بيعة.`);
  if (config.drawerMode === "serial" || config.drawerMode === "emptyPrint" || config.drawerMode === "rawKick") lines.push("زر «الجرار» يفتح الدرج ثم يعرض شاشة عدّ النقد.");
  return lines;
}

/* ───────────── الوصل ───────────── */

export interface ReceiptLine {
  name: string;
  quantity: string;
  unitPrice: string;
  total: string;
}

export interface ReceiptData {
  businessName: string;
  branchName: string;
  cashierName: string;
  saleNumber: number | null;
  when: Date;
  customerName: string | null;
  lines: ReceiptLine[];
  discountTotal: string;
  total: string;
  payments: { method: string; amount: string; tenderedAmount: string | null; changeAmount: string }[];
  test?: boolean;
}

const PAYMENT_LABELS: Record<string, string> = { Cash: "نقداً", Card: "بطاقة", Credit: "آجل" };

function escapeHtml(value: string) {
  return value.replace(/[&<>"']/g, (char) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", "\"": "&quot;", "'": "&#39;" })[char] ?? char);
}

export function buildReceiptHtml(data: ReceiptData, paperWidth: PaperWidth): string {
  const width = paperWidth === "58" ? 58 : 80;
  const font = paperWidth === "58" ? 11 : 12.5;
  // الكمية السالبة = صنف مُرجع داخل الفاتورة؛ الأرقام السالبة تُعرض باتجاه LTR حتى تبقى الإشارة في مكانها.
  const signed = (value: string) => `<bdi dir="ltr">${escapeHtml(value)}</bdi>`;
  const rows = data.lines.map((line) => {
    const returned = line.quantity.trim().startsWith("-");
    const quantity = returned ? line.quantity.trim().slice(1) : line.quantity;
    // سطر العرض (خصم الحزمة) بلا سعر وحدة: العدد وحده.
    const figures = line.unitPrice ? `${escapeHtml(quantity)} × ${escapeHtml(line.unitPrice)}` : `العدد ${escapeHtml(quantity)}`;
    return `<tr><td class="name" colspan="3">${escapeHtml(line.name)}${returned ? " (مرتجع)" : ""}</td></tr>
<tr class="nums"><td>${figures}</td><td></td><td class="amt">${signed(line.total)}</td></tr>`;
  }).join("");
  const payments = data.payments.map((payment) => {
    if (payment.amount.trim().startsWith("-")) {
      return `<div class="row"><span>مُرجع للزبون نقداً</span><span>${escapeHtml(payment.amount.trim().slice(1))}</span></div>`;
    }
    const label = PAYMENT_LABELS[payment.method] ?? payment.method;
    const change = Number(payment.changeAmount) > 0 ? `<div class="row"><span>الباقي</span><span>${escapeHtml(payment.changeAmount)}</span></div>` : "";
    const tendered = payment.tenderedAmount && payment.tenderedAmount !== payment.amount
      ? `<div class="row"><span>المستلم</span><span>${escapeHtml(payment.tenderedAmount)}</span></div>` : "";
    return `<div class="row"><span>${escapeHtml(label)}</span><span>${escapeHtml(payment.amount)}</span></div>${tendered}${change}`;
  }).join("");
  const when = data.when.toLocaleString("ar-EG", { timeZone: "Asia/Hebron" });
  const discount = Number(data.discountTotal) > 0 ? `<div class="row"><span>الخصم</span><span>${escapeHtml(data.discountTotal)}</span></div>` : "";
  return `<!DOCTYPE html>
<html lang="ar" dir="rtl">
<head>
<meta charset="utf-8">
<title>وصل</title>
<style>
@page { size: ${width}mm auto; margin: 0; }
* { box-sizing: border-box; }
html, body { margin: 0; padding: 0; background: #fff; color: #000; }
body { width: ${width}mm; padding: 2mm 3mm; font: ${font}px/1.35 Tahoma, Arial, sans-serif; }
h1 { margin: 0; font-size: ${font + 3}px; text-align: center; }
.center { text-align: center; }
.row { display: flex; justify-content: space-between; gap: 4px; }
hr { border: 0; border-top: 1px dashed #000; margin: 4px 0; }
table { width: 100%; border-collapse: collapse; }
td { padding: 0; vertical-align: top; }
td.name { font-weight: 700; padding-top: 3px; }
td.amt { text-align: left; white-space: nowrap; }
.total { font-size: ${font + 3}px; font-weight: 700; }
.foot { margin-top: 6px; text-align: center; }
</style>
</head>
<body>
<h1>${escapeHtml(data.businessName)}</h1>
<div class="center">${escapeHtml(data.branchName)}</div>
${data.test ? `<div class="center"><strong>وصل تجريبي</strong></div>` : ""}
<hr>
${data.saleNumber != null ? `<div class="row"><span>رقم الفاتورة</span><span>${data.saleNumber}</span></div>` : ""}
<div class="row"><span>التاريخ</span><span>${escapeHtml(when)}</span></div>
<div class="row"><span>الكاشير</span><span>${escapeHtml(data.cashierName)}</span></div>
${data.customerName ? `<div class="row"><span>الزبون</span><span>${escapeHtml(data.customerName)}</span></div>` : ""}
<hr>
<table>${rows}</table>
<hr>
${discount}
<div class="row total"><span>المجموع</span><span>${signed(data.total)} ₪</span></div>
${payments ? `<hr>${payments}` : ""}
<div class="foot">شكراً لزيارتكم</div>
</body>
</html>`;
}

/**
 * يطبع الوصل من إطار مخفي على الطابعة الافتراضية. لا يفتح نافذة جديدة، حتى تعمل الطباعة الصامتة
 * (Chrome مع --kiosk-printing). يعيد false إن تعذر.
 */
export function printReceiptHtml(html: string): boolean {
  if (typeof document === "undefined") return false;
  const frame = document.createElement("iframe");
  frame.setAttribute("aria-hidden", "true");
  frame.style.position = "fixed";
  frame.style.width = "0";
  frame.style.height = "0";
  frame.style.border = "0";
  frame.style.visibility = "hidden";
  document.body.appendChild(frame);
  const target = frame.contentWindow;
  if (!target) { frame.remove(); return false; }
  try {
    target.document.open();
    target.document.write(html);
    target.document.close();
    target.focus();
    target.print();
  } catch {
    frame.remove();
    return false;
  }
  window.setTimeout(() => frame.remove(), 2000);
  return true;
}

/* ───────────── درج النقود: أمر ESC/POS مباشر ───────────── */

/** ESC p m t1 t2: نبضة على المنفذ 2 (المعتاد لدرج النقود)، 50 ملّي ثانية تشغيل و500 إيقاف. */
export const DRAWER_KICK = new Uint8Array([0x1b, 0x70, 0x00, 0x19, 0xfa]);

interface SerialPortLike {
  open(options: { baudRate: number }): Promise<void>;
  close(): Promise<void>;
  writable: WritableStream<Uint8Array> | null;
}

interface SerialLike {
  getPorts(): Promise<SerialPortLike[]>;
  requestPort(): Promise<SerialPortLike>;
}

function serialApi(): SerialLike | null {
  if (typeof navigator === "undefined") return null;
  return (navigator as Navigator & { serial?: SerialLike }).serial ?? null;
}

export function isSerialSupported(): boolean {
  return serialApi() !== null;
}

/** يربط منفذ الطابعة بهذا الجهاز (المتصفح يحفظ الإذن). يحتاج نقرة من المستخدم. */
export async function chooseDrawerPort(): Promise<string> {
  const serial = serialApi();
  if (!serial) return "هذا المتصفح لا يدعم الاتصال بالمنافذ. استخدم Chrome أو Edge على ويندوز.";
  try {
    await serial.requestPort();
    return "تم ربط منفذ الطابعة بهذا الجهاز.";
  } catch {
    return "لم يُختر منفذ.";
  }
}

/** يرسل أمر فتح الدرج إلى أول منفذ مسموح على هذا الجهاز. */
export async function kickSerialDrawer(): Promise<{ ok: boolean; message: string }> {
  const serial = serialApi();
  if (!serial) return { ok: false, message: "هذا المتصفح لا يدعم فتح الدرج المباشر." };
  const [port] = await serial.getPorts().catch(() => [] as SerialPortLike[]);
  if (!port) return { ok: false, message: "لم يُربط منفذ الطابعة على هذا الجهاز بعد. اربطه من الإعدادات، القيم الأولية." };
  let opened = false;
  try {
    await port.open({ baudRate: 9600 });
    opened = true;
    const writer = port.writable?.getWriter();
    if (!writer) return { ok: false, message: "منفذ الطابعة لا يقبل الكتابة." };
    await writer.write(DRAWER_KICK);
    writer.releaseLock();
    return { ok: true, message: "تم إرسال أمر فتح الدرج." };
  } catch {
    return { ok: false, message: "تعذر فتح الدرج. تأكد أن الطابعة متصلة وأن المنفذ غير مستخدم من برنامج آخر." };
  } finally {
    if (opened) await port.close().catch(() => undefined);
  }
}

/* ───────────── درج النقود: أمر طباعة فارغ عبر برنامج الفرع ───────────── */

export interface LocalPrinter {
  name: string;
  isDefault: boolean;
  paperSources: string[];
}

export interface LocalPrinterList {
  supported: boolean;
  message: string | null;
  printers: LocalPrinter[];
}

function normalizeSource(name: string) {
  return name.toLowerCase().replace(/[^a-z]/g, "");
}

/** كبرنامج الفرع: مصدر لا يسحب ولا يقص (No Cut No Feed أو NoCut NoFeed). */
export function isNoCutNoFeed(name: string) {
  const text = normalizeSource(name);
  return text.includes("nocut") && text.includes("nofeed");
}

/** الطابعة التي يستخدمها برنامج الفرع: المحفوظة، وإلا التي فيها No Cut No Feed، وإلا الافتراضية، وإلا الأولى. */
export function pickLocalPrinter(printers: LocalPrinter[], wanted: string): LocalPrinter | undefined {
  return (wanted ? printers.find((item) => item.name.toLowerCase() === wanted.toLowerCase()) : undefined)
    ?? printers.find((item) => item.paperSources.some(isNoCutNoFeed))
    ?? printers.find((item) => item.isDefault)
    ?? printers[0];
}

/** طابعات جهاز الكاشير ومصادر ورقها، من برنامج الفرع على الجهاز نفسه. */
export async function listLocalPrinters(session: DeviceSession): Promise<LocalPrinterList> {
  try {
    const response = await fetch("/api/local-printer/printers", { headers: deviceHeaders(session) });
    const body = await response.json().catch(() => ({})) as Partial<LocalPrinterList>;
    if (!response.ok || typeof body.supported !== "boolean") {
      return { supported: false, message: "تعذر الوصول إلى برنامج الفرع على هذا الجهاز.", printers: [] };
    }
    return { supported: body.supported, message: body.message ?? null, printers: Array.isArray(body.printers) ? body.printers : [] };
  } catch {
    return { supported: false, message: "تعذر الوصول إلى برنامج الفرع على هذا الجهاز.", printers: [] };
  }
}

async function agentDrawer(session: DeviceSession, config: ReceiptPrinterConfig, method: "emptyPrint" | "raw"): Promise<{ ok: boolean; message: string }> {
  const result = await postLocal(session, "/api/local-printer/open-drawer", { printerName: config.drawerPrinter || null, paperSource: config.drawerPaperSource || null, method });
  return { ok: result.ok, message: result.message || (result.ok ? "تم فتح الدرج." : "تعذر فتح الدرج.") };
}

/** يفتح الدرج دون طباعة بالطريقة المختارة للنقطة. */
export async function kickCashDrawer(session: DeviceSession, config: ReceiptPrinterConfig): Promise<{ ok: boolean; message: string }> {
  if (config.drawerMode === "rawKick") return agentDrawer(session, config, "raw");
  if (config.drawerMode === "emptyPrint") return agentDrawer(session, config, "emptyPrint");
  if (config.drawerMode === "serial") return kickSerialDrawer();
  return { ok: false, message: "طريقة فتح الدرج المختارة لا تفتحه دون طباعة." };
}

export interface DirectPrintResult {
  ok: boolean;
  message: string;
  /** الجهاز ليس عليه برنامج الفرع: تُستخدم طباعة المتصفح بدلاً منه. */
  unsupported: boolean;
  /** الطباعة بدأت ولم تنتهِ بعد: النتيجة النهائية تصل هنا والشاشة حرة. */
  later?: Promise<DirectPrintResult>;
}

export async function postLocal(session: DeviceSession, path: string, payload: unknown): Promise<DirectPrintResult> {
  try {
    const response = await fetch(path, {
      method: "POST",
      headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
      body: JSON.stringify(payload),
    });
    const body = await response.json().catch(() => ({})) as { ok?: boolean; message?: string; unsupported?: boolean };
    if (response.status === 404 || (response.ok && typeof body.ok !== "boolean")) {
      return { ok: false, message: "برنامج الفرع على هذا الجهاز لا يدعم الطباعة المباشرة بعد.", unsupported: true };
    }
    if (!response.ok) return { ok: false, message: body.message || "تعذرت الطباعة.", unsupported: false };
    return { ok: body.ok === true, message: body.message || "", unsupported: body.unsupported === true };
  } catch {
    return { ok: false, message: "تعذر الوصول إلى برنامج الفرع.", unsupported: true };
  }
}

/**
 * يطبع الوصل كالقديم: مباشرة على الطابعة المضبوطة عبر برنامج الفرع دون نافذة.
 * إن لم يكن على الجهاز برنامج الفرع، يُطبع من المتصفح.
 */
export async function printReceipt(session: DeviceSession, config: ReceiptPrinterConfig, data: ReceiptData): Promise<{ ok: boolean; message: string }> {
  const direct = await postLocal(session, "/api/local-printer/print-receipt", {
    printerName: config.drawerPrinter || null,
    paperSource: config.receiptPaperSource || null,
    paperWidth: config.paperWidth,
    businessName: data.businessName,
    branchName: data.branchName,
    cashierName: data.cashierName,
    saleNumber: data.saleNumber,
    when: data.when.toLocaleString("ar-EG", { timeZone: "Asia/Hebron" }),
    customerName: data.customerName,
    lines: data.lines,
    discountTotal: data.discountTotal,
    total: data.total,
    payments: data.payments,
    test: data.test === true,
  });
  if (!direct.unsupported) return direct;
  return printReceiptHtml(buildReceiptHtml(data, config.paperWidth))
    ? { ok: true, message: "أُرسل الوصل إلى الطباعة من المتصفح." }
    : { ok: false, message: "تعذرت طباعة الوصل." };
}
