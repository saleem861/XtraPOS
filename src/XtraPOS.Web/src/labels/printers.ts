import { listLocalPrinters, postLocal, type DirectPrintResult, type LocalPrinter } from "../pos/receiptPrinter";
import { localAgentUrl, probeLocalAgentStatus } from "../setup/branchAgentLocal";
import type { DeviceSession } from "../types/setup";

/**
 * كيف تصل الشاشة إلى طابعة الملصقات:
 * branch: برنامج الفرع يقدّم الشاشة نفسها. service: الشاشة من الموقع (محل سحابي أو جهاز تابع) وخدمة VellPOS على هذا الكمبيوتر.
 * window: نافذة طباعة المتصفح، ولا يمكن للمتصفح أن يختار طابعة بنفسه. service = سبب عدم توفر الخدمة على كمبيوتر ويندوز.
 */
export interface LabelPrinters {
  via: "branch" | "service" | "window";
  printers: LocalPrinter[];
  service?: "missing" | "outdated";
}

export const SERVICE_SETUP_URL = "/downloads/XtraPOS-BranchAgent-Setup.exe";

const onWindows = () => /windows/i.test(navigator.userAgent);

export async function readLabelPrinters(session: DeviceSession, windows = onWindows()): Promise<LabelPrinters> {
  const branch = await listLocalPrinters(session);
  if (branch.supported) return { via: "branch", printers: branch.printers };
  if (!windows) return { via: "window", printers: [] };
  // المتصفح قد يسأل المستخدم أول مرة عن السماح بالوصول إلى هذا الكمبيوتر، فالمهلة أطول من فحص الإعداد.
  if (!await probeLocalAgentStatus(10_000)) return { via: "window", printers: [], service: "missing" };
  try {
    const response = await fetch(localAgentUrl("/printers"));
    const body = await response.json().catch(() => null) as { supported?: boolean; printers?: LocalPrinter[] } | null;
    if (response.ok && body?.supported && Array.isArray(body.printers)) return { via: "service", printers: body.printers };
  } catch {
    // خدمة قديمة لا تعرف الطلب.
  }
  return { via: "window", printers: [], service: "outdated" };
}

export async function printOn(session: DeviceSession, printers: LabelPrinters | null, request: unknown): Promise<DirectPrintResult> {
  if (printers?.via === "window") return { ok: false, message: "", unsupported: true };
  if (printers?.via !== "service") return postLocal(session, "/api/local-printer/print-labels", request);
  try {
    const response = await fetch(localAgentUrl("/print-labels"), { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(request) });
    const body = await response.json().catch(() => null) as { ok?: boolean; message?: string } | null;
    return { ok: response.ok && body?.ok === true, message: body?.message || "تعذر الإرسال إلى الطابعة.", unsupported: false };
  } catch {
    // لا تُفتح نافذة المتصفح هنا: قد تكون الملصقات وصلت إلى الطابعة قبل انقطاع الجواب.
    return { ok: false, message: "انقطع الاتصال بخدمة VellPOS على هذا الكمبيوتر. تأكد من الطابعة قبل الإعادة.", unsupported: false };
  }
}
