import { listLocalPrinters, postLocal, type DirectPrintResult, type LocalPrinter } from "../pos/receiptPrinter";
import type { DeviceSession } from "../types/setup";

/**
 * كيف تصل الشاشة إلى طابعة الملصقات:
 * branch: برنامج الفرع على هذا الجهاز يطبع مباشرة على الطابعة المثبّتة.
 * window: نافذة طباعة المتصفح (محل سحابي أو جوال)، ولا يمكن للمتصفح أن يختار طابعة بنفسه.
 * قرار المالك 30 ديسمبر 2026: أجهزة المحل السحابي تعمل بلا أي خدمة تُنزَّل على الكمبيوتر.
 */
export interface LabelPrinters {
  via: "branch" | "window";
  printers: LocalPrinter[];
}

export async function readLabelPrinters(session: DeviceSession): Promise<LabelPrinters> {
  const branch = await listLocalPrinters(session);
  return branch.supported ? { via: "branch", printers: branch.printers } : { via: "window", printers: [] };
}

export async function printOn(session: DeviceSession, printers: LabelPrinters | null, request: unknown): Promise<DirectPrintResult> {
  if (printers?.via === "window") return { ok: false, message: "", unsupported: true };
  return postLocal(session, "/api/local-printer/print-labels", request);
}
