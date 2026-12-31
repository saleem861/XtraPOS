/**
 * حالة اتصال الجهاز التابع بالمركز: تتغير مع كل طلب للخادم (نجح أو انقطع)، ومع أحداث المتصفح،
 * وبفحص دوري لـ /health. الشاشات تقرأها قبل أن تبدأ عملية تحتاج اتصالاً.
 */
export interface ConnectionState {
  online: boolean;
  /** آخر مرة رد فيها الخادم. */
  lastReachableAt: string | null;
}

let state: ConnectionState = {
  online: typeof navigator === "undefined" ? true : navigator.onLine !== false,
  lastReachableAt: null,
};
const listeners = new Set<() => void>();

function emit(next: ConnectionState) {
  if (next.online === state.online && next.lastReachableAt === state.lastReachableAt) return;
  state = next;
  for (const listener of listeners) listener();
}

export function connectionState(): ConnectionState {
  return state;
}

export function isOnline(): boolean {
  return state.online;
}

export function subscribeConnection(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function reportReachable(at = new Date()): void {
  emit({ online: true, lastReachableAt: at.toISOString() });
}

export function reportUnreachable(): void {
  emit({ ...state, online: false });
}

/** هل رد الخادم على أي طلب بعد هذا الوقت؟ رد واحد يكفي دليلاً على أن الشبكة تعمل، ولو تأخر طلب غيره. */
export function reachedSince(time: number): boolean {
  return state.lastReachableAt !== null && Date.parse(state.lastReachableAt) >= time;
}

/** للاختبارات. */
export function resetConnectionForTests(online = true): void {
  state = { online, lastReachableAt: null };
  listeners.clear();
}

/** ردود البوابة حين يكون خادم الموقع نفسه متوقفاً: تُعدّ انقطاعاً. */
export function isGatewayFailure(status: number): boolean {
  return status === 502 || status === 503 || status === 504;
}

const ONLINE_PROBE_MS = 60_000;
const OFFLINE_PROBE_MS = 10_000;
/** فحص واحد تأخر لا يعني انقطاعاً (خط مزدحم برفع أو تنزيل): يُعاد مرة بعد هذه المهلة قبل إعلان «دون اتصال». */
const RECHECK_MS = 2000;

/** فحص دوري لـ /health (طلب خلفي لا يظهر انتظاراً): كل 10 ثوانٍ دون اتصال، وكل دقيقة مع الاتصال. */
export function startConnectionWatch(probe: () => Promise<boolean> = probeHealth): () => void {
  let stopped = false;
  let timer = 0;
  const check = async () => {
    window.clearTimeout(timer);
    const started = Date.now();
    const answered = async () => await probe().catch(() => false) || reachedSince(started);
    let reachable = await answered();
    if (!reachable && !stopped && state.online && navigator.onLine !== false) {
      await new Promise((resolve) => window.setTimeout(resolve, RECHECK_MS));
      reachable = reachedSince(started) || await answered();
    }
    if (stopped) return;
    if (reachable) reportReachable();
    else reportUnreachable();
    timer = window.setTimeout(() => void check(), state.online ? ONLINE_PROBE_MS : OFFLINE_PROBE_MS);
  };
  const onOffline = () => reportUnreachable();
  const onOnline = () => void check();
  window.addEventListener("offline", onOffline);
  window.addEventListener("online", onOnline);
  // الهاتف يجمّد التطبيق في الخلفية: عند الرجوع إليه يُفحص الاتصال فوراً لا بعد دقيقة.
  const onVisible = () => { if (document.visibilityState === "visible") void check(); };
  document.addEventListener("visibilitychange", onVisible);
  void check();
  return () => {
    stopped = true;
    window.clearTimeout(timer);
    window.removeEventListener("offline", onOffline);
    window.removeEventListener("online", onOnline);
    document.removeEventListener("visibilitychange", onVisible);
  };
}

export async function probeHealth(): Promise<boolean> {
  const controller = new AbortController();
  const timeout = window.setTimeout(() => controller.abort(), 5000);
  try {
    const response = await fetch("/health", { cache: "no-store", signal: controller.signal });
    return response.ok;
  } finally {
    window.clearTimeout(timeout);
  }
}
