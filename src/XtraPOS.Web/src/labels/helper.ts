import { deviceHeaders } from "../api/client";
import { inBackground } from "../components/waitingActivity";
import { directPrintFile, PRINT_SETUP_FILE, saveCmdFile } from "../pos/directPrint";
import type { DirectPrintResult, LocalPrinter } from "../pos/receiptPrinter";
import type { DeviceSession } from "../types/setup";
import { readLabelSettings, saveLabelSettings } from "./settings";

/**
 * أداة طباعة الباركود على ويندوز للمحل السحابي: ملف يُفتح مرة واحدة، فيربط الروابط vellpos-labels: بنص صغير على الكمبيوتر.
 * عند كل طباعة يفتح المتصفح الرابط، فيأخذ النص الملصقات من الموقع ويطبعها على الطابعة المثبّتة بمقاس الرول نفسه ثم يُغلق.
 * لا خدمة تبقى شغالة، ولا علاقة لها بنافذة Chrome ولا بطباعة الوصل المباشرة (المالك 31 ديسمبر 2026: الاثنان على الجهاز نفسه).
 */
const KEY = "vellpos.labels.helper.v1";
const PENDING = "vellpos.labels.helper.pending";
const POLL_MS = 700;
/** اتصال معلّق لا يوقف المتابعة: يُترك ويُسأل من جديد. */
const ANSWER_MS = 4000;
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

async function follow(ticket: string, takeMs: number, stopped?: () => boolean, onTaken?: () => void): Promise<TicketResult | "untaken" | "silent"> {
  const start = Date.now();
  let takenAt = 0;
  for (;;) {
    await new Promise((resolve) => window.setTimeout(resolve, POLL_MS));
    const answer = await inBackground(() => fetch(`/api/labels/tickets/${ticket}/state`, { signal: AbortSignal.timeout(ANSWER_MS) })).then((response) => response.ok ? response.json() as Promise<TicketState> : null).catch(() => null);
    if (answer?.state === "done" && answer.result) { keep(answer.result.printers); return answer.result; }
    if (answer?.state === "gone") return takenAt ? "silent" : "untaken";
    if (answer?.state === "taken" && !takenAt) { takenAt = Date.now(); onTaken?.(); }
    if (takenAt ? Date.now() - takenAt > PRINT_MS : stopped?.() || Date.now() - start > takeMs) {
      if (takenAt) return "silent";
      const cancel = await fetch(`/api/labels/tickets/${ticket}/cancel`, { method: "POST" }).then((response) => response.json() as Promise<{ cancelled: boolean }>).catch(() => null);
      if (cancel?.cancelled === false) { takenAt = Date.now(); continue; }
      return "untaken";
    }
  }
}

const UNTAKEN = "لم تعمل أداة طباعة الباركود. إن سألك المتصفح فاضغط «فتح»، وإن لم يسألك ففعّل طباعة الباركود من جديد.";
const SENT: DirectPrintResult = { ok: true, message: "", unsupported: false };
const failed = (message: string): DirectPrintResult => ({ ok: false, message, unsupported: false });

async function run(session: DeviceSession, body: unknown): Promise<DirectPrintResult> {
  try {
    const ticket = await issue(session, body);
    openLink(ticket);
    const answer = await follow(ticket, TAKE_MS);
    if (answer === "untaken") return failed(UNTAKEN);
    if (answer === "silent") return failed("بدأت الطباعة ولم يصل جواب الطابعة. تأكد من الملصقات قبل أن تعيد الطباعة.");
    return { ok: answer.ok, message: answer.message ?? "", unsupported: false };
  } catch (cause) {
    return failed(cause instanceof Error ? cause.message : "تعذر الإرسال إلى الطابعة.");
  }
}

/**
 * الشاشة لا تنتظر انتهاء الورق: متى أخذت الأداة الملصقات تُعدّ مُرسلة، ويصل الجواب النهائي في later
 * (المالك 31 ديسمبر 2026: طبعت والرسالة بقيت على الشاشة وقتاً طويلاً).
 */
export async function printWithHelper(session: DeviceSession, request: unknown): Promise<DirectPrintResult> {
  try {
    const ticket = await issue(session, { kind: "print", job: request });
    openLink(ticket);
    return await new Promise<DirectPrintResult>((resolve, reject) => {
      let taken = false;
      const later: Promise<DirectPrintResult> = follow(ticket, TAKE_MS, undefined, () => { taken = true; resolve({ ...SENT, later }); }).then((answer): DirectPrintResult => {
        if (answer === "untaken") return failed(UNTAKEN);
        // أخذت الملصقات ولم يصل جوابها: الورق أمام المستخدم، فلا نقول له إنها فشلت.
        if (answer === "silent") return SENT;
        return { ok: answer.ok, message: answer.message ?? "", unsupported: false };
      });
      later.then((answer) => { if (!taken) resolve(answer); }, reject);
    });
  } catch (cause) {
    return failed(cause instanceof Error ? cause.message : "تعذر الإرسال إلى الطابعة.");
  }
}

/** يعيد قراءة طابعات الكمبيوتر عبر الأداة المفعّلة. */
export const readHelperPrinters = (session: DeviceSession) => run(session, { kind: "printers" });

/** طابعة الوصولات: تصبح الافتراضية في ويندوز، والوصل المباشر يستعملها دائماً (--use-system-default-printer). */
export const setReceiptPrinter = (session: DeviceSession, printer: string) => run(session, { kind: "default", printer });

/** طابعة الباركود لكل ورق الرول على هذا الجهاز. */
export function setLabelPrinter(name: string) {
  const settings = readLabelSettings();
  const rolls = settings.papers.filter((paper) => paper.kind === "roll").map((paper) => [paper.id, name]);
  saveLabelSettings({ ...settings, printers: { ...settings.printers, ...Object.fromEntries(rolls) } });
}

export function labelPrinter(): string {
  const settings = readLabelSettings();
  return settings.papers.filter((paper) => paper.kind === "roll").map((paper) => settings.printers[paper.id]).find(Boolean) ?? "";
}

function setupArrived(answer: TicketResult | null): boolean {
  try { localStorage.removeItem(PENDING); } catch { /* تصفح خاص */ }
  if (!answer?.ok) return false;
  keep(answer.printers);
  if (answer.printer) setLabelPrinter(answer.printer);
  return true;
}

/** ملف التفعيل الواحد للوصل والباركود. قد يعيد فتح المتصفح، فتُقرأ الطابعات بعد العودة (resumeSetup). */
export async function downloadSetup(session: DeviceSession): Promise<string> {
  const ticket = await issue(session, { kind: "printers" });
  try { localStorage.setItem(PENDING, ticket); } catch { /* تصفح خاص */ }
  saveCmdFile(PRINT_SETUP_FILE, directPrintFile(ticket));
  return ticket;
}

/** true: وصلت الطابعات من ملف التفعيل. */
export async function resumeSetup(): Promise<boolean> {
  let ticket: string | null = null;
  try { ticket = localStorage.getItem(PENDING); } catch { /* تصفح خاص */ }
  if (!ticket) return false;
  const answer = await inBackground(() => fetch(`/api/labels/tickets/${ticket}/state`)).then((response) => response.ok ? response.json() as Promise<TicketState> : null).catch(() => null);
  return (answer?.state === "done" || answer?.state === "gone") && setupArrived(answer.result);
}

/** ينزّل الملف وينتظر أن يفتحه المستخدم. */
export async function setupHelper(session: DeviceSession, stopped: () => boolean): Promise<boolean> {
  const answer = await follow(await downloadSetup(session), SETUP_MS, stopped);
  return typeof answer === "object" && setupArrived(answer);
}
