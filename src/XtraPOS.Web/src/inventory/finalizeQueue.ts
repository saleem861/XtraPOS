/**
 * التثبيت الفوري (المالك 30 نوفمبر 2026): الضغط على «تثبيت الجرد» يُظهر الملخص فوراً،
 * وطلب التثبيت يُرسل في الخلفية من هنا — لا من الشاشة — فيكمل حتى لو خرج المستخدم منها.
 * الطلب محفوظ على الجهاز (localStorage) ويُعاد تلقائياً عند انقطاع الشبكة أو المركز، وعند فتح التطبيق من جديد.
 * رفض نهائي من الخادم (4xx) يُحفظ ويظهر للمستخدم عند فتح الجرد، والجرد يبقى مفتوحاً على المركز ليُكمَل.
 */

export interface FinalizeJob {
  sessionId: string;
  /** فرع الجرد حين يكون غير فرع الجهاز ("" لفرع الجهاز). */
  branchId: string;
  counts: { itemId: string; quantity: number }[];
  createdAt: string;
}

export interface FinalizeFailure {
  sessionId: string;
  message: string;
}

type Send = (job: FinalizeJob) => Promise<unknown>;

const JOB_PREFIX = "xtrapos.inventory.finalize.";
const FAILED_KEY = "xtrapos.inventory.finalizeFailed";
export const FINALIZE_FAILED_EVENT = "xtrapos-inventory-finalize-failed";
const running = new Set<string>();

function storage(): Storage | null {
  try {
    return window.localStorage;
  } catch {
    return null;
  }
}

export function saveFinalizeJob(job: FinalizeJob) {
  try { storage()?.setItem(JOB_PREFIX + job.sessionId, JSON.stringify(job)); } catch { /* الجهاز بلا تخزين: يبقى في الذاكرة */ }
}

function dropFinalizeJob(sessionId: string) {
  try { storage()?.removeItem(JOB_PREFIX + sessionId); } catch { /* لا شيء */ }
}

export function storedFinalizeJobs(): FinalizeJob[] {
  const store = storage();
  if (!store) return [];
  const jobs: FinalizeJob[] = [];
  for (let index = 0; index < store.length; index += 1) {
    const key = store.key(index);
    if (!key?.startsWith(JOB_PREFIX)) continue;
    try {
      const job = JSON.parse(store.getItem(key) ?? "") as FinalizeJob;
      if (job && typeof job.sessionId === "string" && Array.isArray(job.counts)) jobs.push(job);
    } catch {
      store.removeItem(key);
    }
  }
  return jobs;
}

export function isFinalizePending(sessionId: string): boolean {
  return running.has(sessionId) || storedFinalizeJobs().some((job) => job.sessionId === sessionId);
}

function recordFailure(failure: FinalizeFailure) {
  try {
    const store = storage();
    const current = JSON.parse(store?.getItem(FAILED_KEY) ?? "[]") as FinalizeFailure[];
    store?.setItem(FAILED_KEY, JSON.stringify([...current.filter((entry) => entry.sessionId !== failure.sessionId), failure]));
  } catch { /* لا شيء */ }
  window.dispatchEvent(new CustomEvent(FINALIZE_FAILED_EVENT, { detail: failure }));
}

/** إخفاقات التثبيت في الخلفية منذ آخر عرض، ثم تُمسح. */
export function takeFinalizeFailures(): FinalizeFailure[] {
  try {
    const store = storage();
    const current = JSON.parse(store?.getItem(FAILED_KEY) ?? "[]") as FinalizeFailure[];
    store?.removeItem(FAILED_KEY);
    return Array.isArray(current) ? current : [];
  } catch {
    return [];
  }
}

function statusOf(error: unknown): number | undefined {
  const status = (error as { status?: unknown } | null)?.status;
  return typeof status === "number" ? status : undefined;
}

/** مهلة الإعادة: 1، 2، 4، 8، 15 ثانية ثم كل 30 ثانية. */
export function retryDelay(attempt: number): number {
  return attempt > 5 ? 30000 : Math.min(15000, 1000 * 2 ** (attempt - 1));
}

/**
 * يرسل التثبيت حتى ينجح. ينتظر أولاً طلب حفظ كان في الطريق (before)، فلا يتزامن طلبان على نفس الجلسة.
 * يرجع true عند النجاح، وfalse عند رفض نهائي.
 */
export async function runFinalizeJob(job: FinalizeJob, send: Send, before: Promise<unknown> = Promise.resolve(), wait = (ms: number) => new Promise<void>((resolve) => window.setTimeout(resolve, ms))): Promise<boolean> {
  if (running.has(job.sessionId)) return true;
  running.add(job.sessionId);
  try {
    await before.catch(() => undefined);
    for (let attempt = 1; ; attempt += 1) {
      try {
        await send(job);
        dropFinalizeJob(job.sessionId);
        return true;
      } catch (error) {
        const status = statusOf(error);
        if (status !== undefined && status >= 400 && status < 500 && status !== 408 && status !== 429) {
          dropFinalizeJob(job.sessionId);
          recordFailure({ sessionId: job.sessionId, message: (error as Error).message || "تعذر تثبيت الجرد." });
          return false;
        }
        await wait(retryDelay(attempt));
      }
    }
  } finally {
    running.delete(job.sessionId);
  }
}
