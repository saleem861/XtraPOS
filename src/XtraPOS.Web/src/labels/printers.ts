import { listLocalPrinters, postLocal, type DirectPrintResult, type LocalPrinter } from "../pos/receiptPrinter";
import { isWindows } from "../pos/directPrint";
import { helperPrinters, printWithHelper, resumeSetup } from "./helper";
import type { DeviceSession } from "../types/setup";

/**
 * كيف تصل الشاشة إلى طابعة الملصقات:
 * branch: برنامج الفرع على هذا الجهاز يطبع مباشرة على الطابعة المثبّتة.
 * helper: محل سحابي على ويندوز بعد «تفعيل طباعة الباركود» (helper.ts): تُطبع مباشرة على الطابعة المثبّتة.
 * window: نافذة طباعة المتصفح (محل سحابي أو جوال)، ولا يمكن للمتصفح أن يختار طابعة بنفسه.
 * قرار المالك 30 ديسمبر 2026: أجهزة المحل السحابي تعمل بلا أي خدمة تُنزَّل على الكمبيوتر.
 */
export interface LabelPrinters {
  via: "branch" | "helper" | "window";
  /** كمبيوتر ويندوز لم تُفعَّل عليه أداة الباركود بعد. */
  canSetup?: boolean;
  printers: LocalPrinter[];
}

export async function readLabelPrinters(session: DeviceSession): Promise<LabelPrinters> {
  const branch = await listLocalPrinters(session);
  if (branch.supported) return { via: "branch", printers: branch.printers };
  if (isWindows()) await resumeSetup();
  const helper = isWindows() ? helperPrinters() : null;
  return helper ? { via: "helper", printers: helper } : { via: "window", printers: [], canSetup: isWindows() };
}

export async function printOn(session: DeviceSession, printers: LabelPrinters | null, request: unknown): Promise<DirectPrintResult> {
  if (printers?.via === "window") return { ok: false, message: "", unsupported: true };
  if (printers?.via === "helper") return printWithHelper(session, request);
  return postLocal(session, "/api/local-printer/print-labels", request);
}
