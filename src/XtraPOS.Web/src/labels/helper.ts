import { deviceHeaders } from "../api/client";
import { inBackground } from "../components/waitingActivity";
import { cmdFile, DIRECT_PRINT_FILE, directPrintFile, saveCmdFile } from "../pos/directPrint";
import type { DirectPrintResult, LocalPrinter } from "../pos/receiptPrinter";
import type { DeviceSession } from "../types/setup";
import { installHelper } from "./helperScript";

/**
 * أداة طباعة الباركود على ويندوز للمحل السحابي: ملف يُفتح مرة واحدة، فيربط الروابط vellpos-labels: بنص صغير على الكمبيوتر.
 * عند كل طباعة يفتح المتصفح الرابط، فيأخذ النص الملصقات من الموقع ويطبعها على الطابعة المثبّتة بمقاس الرول نفسه ثم يُغلق.
 * لا خدمة تبقى شغالة، ولا علاقة لها بنافذة Chrome ولا بطباعة الوصل المباشرة (المالك 31 ديسمبر 2026: الاثنان على الجهاز نفسه).
 */
export const LABEL_HELPER_FILE = "VellPOS-Barcode-Print.cmd";
const KEY = "vellpos.labels.helper.v1";
const PENDING = "vellpos.labels.helper.pending";
const POLL_MS = 700;
const TAKE_MS = 60_000;
const PRINT_MS = 120_000;
const SETUP_MS = 9 * 60_000;

interface TicketResult { ok: boolean; message: string | null; printer: string | null; printers: { name: string | null; isDefault: boolean }[] | null }
interface TicketState { state: "waiting" | "taken" | "done" | "gone"; result: TicketResult | null }

/** null: لم تُفعَّل الأداة من هذا المتصفح. */
export function helperPrinters(): LocalPrinter[] | null {
  try {
    const saved: unknown = JSON.parse(localStorage.getItem(KEY) ?? "null");
    return Array.isArray(saved) ? saved.filter((printer): printer is LocalPrinter => typeof printer?.name === "string") : null;
  } catch {
    return null;
  }
}

function keep(printers: TicketResult["printers"] | undefined) {
  if (!printers) return;
  const list = printers.flatMap((printer) => printer.name ? [{ name: printer.name, isDefault: printer.isDefault, paperSources: [] }] : []);
  try { localStorage.setItem(KEY, JSON.stringify(list)); } catch { /* تصفح خاص: تبقى حتى إغلاق الصفحة فقط. */ }
}

async function issue(session: DeviceSession, body: unknown): Promise<string> {
  const response = await fetch("/api/labels/tickets", { method: "POST", headers: { ...deviceHeaders(session), "Content-Type": "application/json" }, body: JSON.stringify(body) });
  const answer = (await response.json().catch(() => null)) as { ticket?: string; message?: string } | null;
  if (!response.ok || !answer?.ticket) throw new Error(answer?.message || "تعذر تجهيز الملصقات للطباعة. أعد المحاولة.");
  return answer.ticket;
}

/** إطار مخفي بدل تغيير عنوان الصفحة، فلا يتحرك البرنامج من مكانه. */
function openLink(ticket: string) {
  document.getElementById("vellpos-labels-link")?.remove();
  const frame = document.createElement("iframe");
  frame.id = "vellpos-labels-link";
  frame.hidden = true;
  frame.src = `vellpos-labels:${ticket}`;
  document.body.appendChild(frame);
}

async function follow(ticket: string, takeMs: number, stopped?: () => boolean): Promise<TicketResult | "untaken" | "silent"> {
  const start = Date.now();
  let takenAt = 0;
  for (;;) {
    await new Promise((resolve) => window.setTimeout(resolve, POLL_MS));
    const answer = await inBackground(() => fetch(`/api/labels/tickets/${ticket}/state`)).then((response) => response.ok ? response.json() as Promise<TicketState> : null).catch(() => null);
    if (answer?.state === "done" && answer.result) { keep(answer.result.printers); return answer.result; }
    if (answer?.state === "gone") return takenAt ? "silent" : "untaken";
    if (answer?.state === "taken") takenAt ||= Date.now();
    if (takenAt ? Date.now() - takenAt > PRINT_MS : stopped?.() || Date.now() - start > takeMs) {
      if (takenAt) return "silent";
      const cancel = await fetch(`/api/labels/tickets/${ticket}/cancel`, { method: "POST" }).then((response) => response.json() as Promise<{ cancelled: boolean }>).catch(() => null);
      if (cancel?.cancelled === false) { takenAt = Date.now(); continue; }
      return "untaken";
    }
  }
}

const failed = (message: string): DirectPrintResult => ({ ok: false, message, unsupported: false });

async function run(session: DeviceSession, body: unknown): Promise<DirectPrintResult> {
  try {
    const ticket = await issue(session, body);
    openLink(ticket);
    const answer = await follow(ticket, TAKE_MS);
    if (answer === "untaken") return failed("لم تعمل أداة طباعة الباركود. إن سألك المتصفح فاضغط «فتح»، وإن لم يسألك ففعّل طباعة الباركود من جديد.");
    if (answer === "silent") return failed("بدأت الطباعة ولم يصل جواب الطابعة. تأكد من الملصقات قبل أن تعيد الطباعة.");
    return { ok: answer.ok, message: answer.message ?? "", unsupported: false };
  } catch (cause) {
    return failed(cause instanceof Error ? cause.message : "تعذر الإرسال إلى الطابعة.");
  }
}

export const printWithHelper = (session: DeviceSession, request: unknown) => run(session, { kind: "print", job: request });

/** يعيد قراءة طابعات الكمبيوتر عبر الأداة المفعّلة. */
export const readHelperPrinters = (session: DeviceSession) => run(session, { kind: "printers" });

/** طابعة الوصولات: تصبح الافتراضية في ويندوز، والوصل المباشر يستعملها دائماً (--use-system-default-printer). */
export const setReceiptPrinter = (session: DeviceSession, printer: string) => run(session, { kind: "default", printer });

/** ملف «تفعيل الطباعة المباشرة» للوصل. يعيد فتح المتصفح، فتُقرأ الطابعات بعد العودة (resumeSetup). */
export async function downloadReceiptSetup(session: DeviceSession): Promise<void> {
  const ticket = await issue(session, { kind: "printers" }).catch(() => "");
  try { localStorage.setItem(PENDING, ticket); } catch { /* تصفح خاص */ }
  saveCmdFile(DIRECT_PRINT_FILE, directPrintFile(ticket));
}

/** true: وصلت الطابعات من ملف الوصل. */
export async function resumeSetup(): Promise<boolean> {
  let ticket: string | null = null;
  try { ticket = localStorage.getItem(PENDING); } catch { /* تصفح خاص */ }
  if (!ticket) return false;
  const answer = await inBackground(() => fetch(`/api/labels/tickets/${ticket}/state`)).then((response) => response.ok ? response.json() as Promise<TicketState> : null).catch(() => null);
  if (answer?.state !== "done" && answer?.state !== "gone") return false;
  localStorage.removeItem(PENDING);
  keep(answer.result?.printers);
  return answer.result?.ok === true;
}

/** ينزّل ملف التفعيل، وينتظر أن يفتحه المستخدم. true: وصلت طابعات هذا الكمبيوتر. */
export async function setupHelper(session: DeviceSession, stopped: () => boolean): Promise<boolean> {
  const ticket = await issue(session, { kind: "printers" });
  saveCmdFile(LABEL_HELPER_FILE, helperFile(ticket));
  const answer = await follow(ticket, SETUP_MS, stopped);
  return typeof answer === "object" && answer.ok;
}

export function helperFile(ticket: string, site = window.location.origin): string {
  return cmdFile(INSTALL.replace("__HELPER__", () => installHelper(site)).replaceAll("__TICKET__", ticket.replace(/[^A-Za-z0-9]/g, "")));
}

const INSTALL = String.raw`$quiet = $env:VELLPOS_QUIET -eq '1'
Add-Type -AssemblyName System.Windows.Forms
function Say($text, $buttons = 'OK') {
  if ($quiet) { return 'Yes' }
  $rtl = [Windows.Forms.MessageBoxOptions]'RtlReading, RightAlign'
  return [Windows.Forms.MessageBox]::Show($text, 'VellPOS', $buttons, 'Information', 'Button1', $rtl)
}
if ((Say 'تفعيل طباعة الباركود على هذا الكمبيوتر. لا يُغلق المتصفح، ولا تتغير طباعة الوصل. هل نتابع؟' 'YesNo') -ne 'Yes') { exit 2 }
try {
__HELPER__
} catch { [void](Say "تعذر التفعيل: $($_.Exception.Message)"); exit 1 }
& ([scriptblock]::Create($script)) 'vellpos-labels:__TICKET__'
[void](Say 'تم التفعيل. ارجع إلى شاشة الباركود واختر طابعة الباركود.')
exit 0
`;
