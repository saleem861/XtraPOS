import type { SaveTransferRequest, TransferClient, TransferDetail, TransferDraftBackup } from "../api/transfers";
import { TransferOfflineError } from "../api/transfers";
import { TRANSFER_BACKUP_KEY, writeDraftBackup } from "./draftAutosave";

/**
 * تثبيت تحويل البضاعة عند انقطاع الاتصال (طلب المالك 17 ديسمبر 2026):
 * العمل لا يتوقف؛ التحويل يُحفظ على هذا الجهاز ويُثبَّت ويُرحَّل تلقائياً عند عودة الاتصال.
 * - صندوق صادر على الجهاز (localStorage) يبقى بعد إغلاق الشاشة أو انقطاع الكهرباء.
 * - إعادة المحاولة كل OUTBOX_RETRY_MS وعند حدث «online»، ما دام التطبيق مفتوحاً.
 * - إن وصل التثبيت للمركز ثم انقطع الرد، تكشف المحاولة التالية أن التحويل ثُبّت فلا يُثبَّت مرتين.
 */

export const TRANSFER_OUTBOX_KEY = "xtrapos.transfer.outbox";
export const OUTBOX_RETRY_MS = 15000;

export interface TransferOutboxEntry {
  id: string;
  transferId: string | null;
  request: SaveTransferRequest;
  backup: TransferDraftBackup;
  queuedAt: string;
}

export type TransferOutboxEvent =
  | { kind: "sent"; id: string; detail: TransferDetail }
  | { kind: "failed"; id: string; message: string }
  | { kind: "changed" };

type Listener = (event: TransferOutboxEvent) => void;
const listeners = new Set<Listener>();
let activeClient: TransferClient | null = null;
let timer: number | null = null;
let running = false;
let onlineHooked = false;

export function readTransferOutbox(): TransferOutboxEntry[] {
  try {
    const text = window.localStorage.getItem(TRANSFER_OUTBOX_KEY);
    const parsed = text ? (JSON.parse(text) as TransferOutboxEntry[]) : [];
    return Array.isArray(parsed) ? parsed : [];
  } catch {
    return [];
  }
}

function writeOutbox(entries: TransferOutboxEntry[]) {
  try {
    if (entries.length === 0) window.localStorage.removeItem(TRANSFER_OUTBOX_KEY);
    else window.localStorage.setItem(TRANSFER_OUTBOX_KEY, JSON.stringify(entries));
  } catch {
    // لا مساحة: تبقى المحاولة في الذاكرة ما دام التطبيق مفتوحاً.
  }
}

function emit(event: TransferOutboxEvent) {
  listeners.forEach((listener) => listener(event));
}

export function subscribeTransferOutbox(listener: Listener): () => void {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

/** يضيف تحويلاً للتثبيت عند عودة الاتصال، ويبدأ المحاولة في الخلفية. */
export function queueTransferSend(client: TransferClient, transferId: string | null, request: SaveTransferRequest, backup: TransferDraftBackup): string {
  const entries = readTransferOutbox();
  const existing = entries.find((entry) => transferId && entry.transferId === transferId);
  const id = existing?.id ?? `send-${Date.now()}-${Math.random().toString(36).slice(2, 8)}`;
  const entry: TransferOutboxEntry = { id, transferId, request: { ...request, transferId }, backup, queuedAt: new Date().toISOString() };
  writeOutbox([...entries.filter((candidate) => candidate.id !== id), entry]);
  emit({ kind: "changed" });
  startTransferOutbox(client);
  return id;
}

/** يربط عميل الجهاز بالصندوق ويستأنف ما بقي فيه (بعد إعادة فتح التطبيق مثلاً). */
export function startTransferOutbox(client: TransferClient) {
  activeClient = client;
  if (!onlineHooked && typeof window !== "undefined") {
    onlineHooked = true;
    window.addEventListener("online", () => { void flushTransferOutbox(); });
  }
  if (readTransferOutbox().length > 0) schedule(0);
}

function schedule(delay: number) {
  if (timer !== null) return;
  timer = window.setTimeout(() => {
    timer = null;
    void flushTransferOutbox();
  }, delay);
}

export async function flushTransferOutbox(): Promise<void> {
  const client = activeClient;
  if (!client || running) return;
  running = true;
  let offline = false;
  try {
    for (const entry of readTransferOutbox()) {
      try {
        const detail = await sendOne(client, entry);
        removeEntry(entry.id);
        emit({ kind: "sent", id: entry.id, detail });
      } catch (cause) {
        if (cause instanceof TransferOfflineError) { offline = true; break; }
        // رفض حقيقي من المركز (صلاحية، كمية...): لا يُعاد؛ تعود المسودة للاستعادة حتى لا يضيع شيء.
        removeEntry(entry.id);
        writeDraftBackup(TRANSFER_BACKUP_KEY, { ...entry.backup, transferId: entry.transferId ?? entry.backup.transferId });
        emit({ kind: "failed", id: entry.id, message: cause instanceof Error && cause.message ? cause.message : "تعذر تثبيت التحويل." });
      }
    }
  } finally {
    running = false;
  }
  if (offline || readTransferOutbox().length > 0) schedule(OUTBOX_RETRY_MS);
}

function removeEntry(id: string) {
  writeOutbox(readTransferOutbox().filter((entry) => entry.id !== id));
  emit({ kind: "changed" });
}

function updateTransferId(id: string, transferId: string) {
  writeOutbox(readTransferOutbox().map((entry) => entry.id === id ? { ...entry, transferId, request: { ...entry.request, transferId } } : entry));
}

async function sendOne(client: TransferClient, entry: TransferOutboxEntry): Promise<TransferDetail> {
  let transferId = entry.transferId;
  if (transferId) {
    // ربما ثُبّت في محاولة سابقة وانقطع الرد: لا يُثبَّت مرتين.
    const current = await client.get(transferId);
    if (current.transfer.status !== "Draft") return current;
  }
  const saved = await client.save({ ...entry.request, transferId });
  transferId = saved.transfer.transferId;
  updateTransferId(entry.id, transferId);
  return client.sendTransfer(transferId);
}

/** للاختبارات فقط. */
export function resetTransferOutboxForTests() {
  if (timer !== null) window.clearTimeout(timer);
  timer = null;
  running = false;
  activeClient = null;
  listeners.clear();
}
