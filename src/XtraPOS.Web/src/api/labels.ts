import type { DirectPrintResult } from "../pos/receiptPrinter";
import { printOn, type LabelPrinters } from "../labels/printers";
import type { agentRequest } from "../labels/layout";
import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

export interface LabelItem {
  itemId: string;
  itemNumber: string;
  itemName: string;
  /** الحجم واللون والنكهة. */
  details: string;
  price: number | null;
  /** كمية آخر توريد لهذا الفرع، أو null إن لم يُورَّد. */
  supplyCount: number | null;
  supplyAt: string | null;
}

export interface LabelJobLine { itemId: string; itemNumber: string | null; itemName: string | null; details: string | null; count: number }

/** Sent: أُرسلت إلى الطابعة. Window: فُتحت نافذة الطباعة. Failed: لم تُرسل. */
export type LabelJobStatus = "Sent" | "Window" | "Failed";

export interface LabelJob {
  jobId: string;
  userName: string;
  deviceName: string | null;
  status: LabelJobStatus;
  statusNote: string | null;
  paperName: string;
  printerName: string | null;
  labelCount: number;
  itemCount: number;
  lines: LabelJobLine[];
  createdAt: string;
}

export type LabelJobSave = Pick<LabelJob, "jobId" | "status" | "statusNote" | "paperName" | "printerName" | "lines">;

export function createLabelsClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  async function call<T>(path: string, fallback: string, body?: unknown): Promise<T> {
    const response = await fetch(`/api/labels${path}`, body === undefined ? { headers } : { method: "POST", headers: { ...headers, "Content-Type": "application/json" }, body: JSON.stringify(body) });
    if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
    const answer = (await response.json().catch(() => null)) as (T & { message?: string }) | null;
    if (!response.ok || !answer) throw new SetupClientError(answer?.message?.trim() || fallback);
    return answer;
  }
  return {
    search: (text: string) => call<{ items: LabelItem[] }>(`/items?${new URLSearchParams({ text: text.trim() })}`, "تعذر البحث عن الصنف."),
    items: (itemIds: string[]) => call<{ items: LabelItem[] }>("/items", "تعذر تحميل الأصناف.", { itemIds }),
    jobs: (before?: string) => call<{ jobs: LabelJob[]; more: boolean }>(before ? `/jobs?${new URLSearchParams({ before })}` : "/jobs", "تعذر تحميل سجل الطباعة."),
    saveJob: (job: LabelJobSave) => call<{ saved: boolean }>("/jobs", "تعذر حفظ سجل الطباعة.", job),
    print: (request: ReturnType<typeof agentRequest>, printers: LabelPrinters | null): Promise<DirectPrintResult> => printOn(session, printers, request),
  };
}

export type LabelsClient = ReturnType<typeof createLabelsClient>;
