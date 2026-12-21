import { requestBackgroundSync, withOutboxLock } from "./backgroundUpload";
import { offlineStore } from "./store";

/**
 * طابور الإرسال: كل عملية تمت دون اتصال (بيع، عدّ، زبون جديد، تحويل...) تُحفظ هنا بمعرّف ثابت،
 * وتُرسل بالترتيب حين يعود الاتصال. المعرّف نفسه يُرسل للخادم، فإعادة الإرسال لا تكرر العملية.
 */
export type OutboxStatus = "pending" | "rejected";

export interface OutboxEntry<T = unknown> {
  id: string;
  kind: string;
  payload: T;
  userId: string;
  createdAt: string;
  /** ترتيب الحفظ على هذا الجهاز (لا يتأثر بتغيير ساعة الجهاز). */
  seq?: number;
  attempts: number;
  status: OutboxStatus;
  lastError?: string;
}

/**
 * نتيجة الإرسال: sent أُرسلت (أو كانت مرسلة من قبل)؛ retry لم تصل (انقطاع أو خطأ مؤقت) فتبقى وتتوقف الدفعة
 * حفاظاً على الترتيب؛ rejected رفضها الخادم بسبب واضح فتبقى للمراجعة ولا تُعاد تلقائياً.
 */
export type SendResult = { outcome: "sent" } | { outcome: "retry"; reason?: string } | { outcome: "rejected"; reason: string };

export type OutboxSender = (entry: OutboxEntry) => Promise<SendResult>;

const senders = new Map<string, OutboxSender>();
const listeners = new Set<() => void>();
let counts = { pending: 0, rejected: 0 };
let flushing: Promise<FlushResult> | null = null;

export interface FlushResult {
  sent: number;
  remaining: number;
  rejected: number;
}

export function registerOutboxSender(kind: string, sender: OutboxSender): () => void {
  senders.set(kind, sender);
  return () => {
    if (senders.get(kind) === sender) senders.delete(kind);
  };
}

export function outboxCounts() {
  return counts;
}

export function subscribeOutbox(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

async function entries(): Promise<OutboxEntry[]> {
  const all = await offlineStore().all<OutboxEntry>("outbox");
  return all.sort((a, b) => (a.seq ?? 0) - (b.seq ?? 0) || a.createdAt.localeCompare(b.createdAt) || a.id.localeCompare(b.id));
}

export async function refreshOutboxCounts(): Promise<void> {
  const all = await entries();
  const next = {
    pending: all.filter((entry) => entry.status === "pending").length,
    rejected: all.filter((entry) => entry.status === "rejected").length,
  };
  if (next.pending === counts.pending && next.rejected === counts.rejected) return;
  counts = next;
  for (const listener of listeners) listener();
}

export async function enqueue<T>(kind: string, payload: T, userId: string, id: string = crypto.randomUUID(), now = new Date()): Promise<OutboxEntry<T>> {
  const store = offlineStore();
  const existing = await store.get<OutboxEntry<T>>("outbox", id);
  if (existing) return existing;
  const seq = ((await store.get<number>("meta", "outboxSeq")) ?? 0) + 1;
  await store.put("meta", "outboxSeq", seq);
  const entry: OutboxEntry<T> = { id, kind, payload, userId, createdAt: now.toISOString(), seq, attempts: 0, status: "pending" };
  await store.put("outbox", id, entry);
  await refreshOutboxCounts();
  // يرسلها عامل الخدمة فور عودة الشبكة ولو أُغلقت الشاشة (backgroundUpload.ts).
  void requestBackgroundSync();
  return entry;
}

export async function pendingEntries(): Promise<OutboxEntry[]> {
  return (await entries()).filter((entry) => entry.status === "pending");
}

export async function rejectedEntries(): Promise<OutboxEntry[]> {
  return (await entries()).filter((entry) => entry.status === "rejected");
}

/** حذف عملية مرفوضة بعد أن راجعها المستخدم. */
export async function dismissEntry(id: string): Promise<void> {
  await offlineStore().delete("outbox", id);
  await refreshOutboxCounts();
}

/** يرسل العمليات المعلّقة بالترتيب، واحدة تلو الأخرى. طلب ثانٍ أثناء الإرسال ينتظر الأول. */
export function flushOutbox(): Promise<FlushResult> {
  // القفل نفسه يأخذه عامل الخدمة (sw-outbox.js): لا يرسلان الطابور معاً فلا تتكرر عملية ولا يختلّ الترتيب.
  flushing ??= withOutboxLock(run).finally(() => { flushing = null; });
  return flushing;
}

async function run(): Promise<FlushResult> {
  let sent = 0;
  let rejected = 0;
  const pending = await pendingEntries();
  for (const entry of pending) {
    const sender = senders.get(entry.kind);
    // لا مُرسِل لهذا النوع بعد: تبقى هي وما بعدها، حفاظاً على الترتيب.
    if (!sender) break;
    let result: SendResult;
    try {
      result = await sender(entry);
    } catch (error) {
      result = { outcome: "retry", reason: error instanceof Error ? error.message : undefined };
    }
    if (result.outcome === "sent") {
      await offlineStore().delete("outbox", entry.id);
      sent += 1;
      continue;
    }
    const next: OutboxEntry = {
      ...entry,
      attempts: entry.attempts + 1,
      status: result.outcome === "rejected" ? "rejected" : "pending",
      lastError: result.reason,
    };
    await offlineStore().put("outbox", entry.id, next);
    if (result.outcome === "rejected") {
      rejected += 1;
      continue;
    }
    break;
  }
  await refreshOutboxCounts();
  if (counts.pending > 0) void requestBackgroundSync();
  return { sent, rejected, remaining: counts.pending };
}

/** للاختبارات. */
export function resetOutboxForTests(): void {
  senders.clear();
  listeners.clear();
  counts = { pending: 0, rejected: 0 };
  flushing = null;
}
