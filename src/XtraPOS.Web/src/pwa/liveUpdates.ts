/**
 * اتصال واحد مفتوح لكل جهاز بالخادم (Server-Sent Events، طلب المالك 29 ديسمبر 2026) بدل مؤقتات تسأل.
 * النوافذ المفتوحة تتقاسمه: نافذة واحدة تحمله وتمرر رسائله للباقي، لأن المتصفح يسمح بستة اتصالات فقط للعنوان نفسه.
 * open: بدأ اتصال جديد (أول مرة، أو بعد نشر إصدار أو انقطاع). hold/stopping/none: من خدمة الفرع قبل استبدالها.
 */
export type LiveMessage = "open" | "hold" | "stopping" | "none";

const URL = "/api/local-update/live";
const NAME = "vellpos-live-updates";
const FIRST_RETRY_MS = 3000;
const LAST_RETRY_MS = 5 * 60_000;
/** الخادم يرسل نبضة كل 25 ثانية؛ صمت أطول يعني خطاً ميتاً (تبديل شبكة، جهاز صحا من السكون). */
const SILENCE_MS = 80_000;

/** whileVisible: هاتف أو جهاز تابع؛ يُغلق الاتصال والشاشة مخفية فلا يستهلك البطارية، ويعود معها. */
export function listenForUpdates(onMessage: (message: LiveMessage) => void, whileVisible: boolean): () => void {
  if (typeof EventSource !== "function") return () => undefined;
  const channel = typeof BroadcastChannel === "function" ? new BroadcastChannel(NAME) : null;
  let source: EventSource | null = null;
  let retry = 0;
  let silence = 0;
  let wait = FIRST_RETRY_MS;
  let turn: AbortController | null = null;
  let release: (() => void) | null = null;

  const deliver = (message: LiveMessage) => {
    channel?.postMessage(message);
    onMessage(message);
  };

  function alive() {
    window.clearTimeout(silence);
    silence = window.setTimeout(() => {
      disconnect();
      connect();
    }, SILENCE_MS);
  }

  function connect() {
    source = new EventSource(URL);
    alive();
    source.addEventListener("beat", alive);
    source.addEventListener("hello", () => {
      alive();
      wait = FIRST_RETRY_MS;
      deliver("open");
    });
    source.addEventListener("update", (event) => deliver((event as MessageEvent<string>).data as LiveMessage));
    source.onerror = () => {
      // المتصفح يعيد الوصل وحده، إلا إن أجاب الخادم بخطأ (502 أثناء النشر، أو خدمة فرع أقدم): نعيده نحن بتباعد.
      if (source?.readyState !== EventSource.CLOSED) return;
      window.clearTimeout(silence);
      retry = window.setTimeout(connect, wait);
      wait = Math.min(wait * 2, LAST_RETRY_MS);
    };
  }

  function disconnect() {
    window.clearTimeout(retry);
    window.clearTimeout(silence);
    source?.close();
    source = null;
  }

  function start() {
    if (turn) return;
    const mine = new AbortController();
    turn = mine;
    if (!navigator.locks) {
      connect();
      return;
    }
    void navigator.locks.request(NAME, { signal: mine.signal }, () => {
      if (mine.signal.aborted) return undefined;
      connect();
      return new Promise<void>((resolve) => { release = resolve; });
    }).catch(() => undefined);
  }

  function stop() {
    turn?.abort();
    turn = null;
    disconnect();
    release?.();
    release = null;
  }

  const onVisible = () => (document.visibilityState === "visible" ? start() : stop());
  if (channel) channel.onmessage = (event: MessageEvent<LiveMessage>) => onMessage(event.data);
  if (whileVisible) document.addEventListener("visibilitychange", onVisible);
  if (!whileVisible || document.visibilityState === "visible") start();
  return () => {
    document.removeEventListener("visibilitychange", onVisible);
    stop();
    channel?.close();
  };
}
