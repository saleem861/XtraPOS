import { useEffect, useState } from "react";
import { FailureDialog } from "../components/FailureDialog";
import { isApiRequest, isBackgroundRequest, isRunningInBackground, isUserInitiatedNow, requestUrl } from "../components/waitingActivity";
import { isGatewayFailure, probeHealth, reachedSince, reportReachable, reportUnreachable } from "./connection";
import { screenWorksOffline } from "./worksOffline";

/**
 * قاعدة المالك (21 ديسمبر 2026): إن طلب المستخدم عملية أو جلسة تحتاج بيانات غير محفوظة على الجهاز،
 * أو تحتاج المركز (إغلاق شيفت، تقارير، أول دخول...)، يُخبَر بوضوح أنها تحتاج اتصالاً.
 */
export const ONLINE_REQUIRED_TITLE = "هذه العملية تحتاج اتصالاً بالمركز";
export const DEFAULT_ONLINE_REASON = "لا اتصال بالإنترنت أو بالمركز الآن، وهذه العملية لا تعمل من البيانات المحفوظة على الجهاز. تأكد من الاتصال ثم أعد المحاولة.";
/** الشبكة سليمة لكن الموقع نفسه يعيد التشغيل (502 أثناء نشر تحديث): لا يُقال للمستخدم إن الإنترنت مقطوع. */
export const SITE_RESTARTING_REASON = "الإنترنت يعمل، لكن موقع البرنامج لا يرد الآن (غالباً تحديث يستغرق أقل من دقيقة). انتظر قليلاً ثم أعد المحاولة.";

const EVENT = "vellpos-online-required";

/**
 * مسارات لها عمل دون اتصال (البيع، الأصناف، التسعير، الزبائن، الجرد، التحويلات، المهام اليومية، الرواتب، توجيه التحقق):
 * شاشاتها تحفظ على الجهاز أو تُظهر النافذة بنفسها بسبب محدد، فلا تُظهرها المراقبة العامة مرة ثانية.
 */
const HANDLED_OFFLINE = [
  "/api/pos/checkout",
  "/api/items",
  "/api/pricing",
  "/api/customers",
  "/api/inventory",
  "/api/transfers",
  "/api/daily-tasks",
  "/api/payroll",
  "/api/pos/membership-routing",
];

/**
 * طلبات تجري مع ضغطة المستخدم ولها بديل دون اتصال، فانقطاعها ليس عملية فشلت: إعدادات تقرؤها شاشة البيع عند فتحها،
 * والدخول والخروج (دخول دون اتصال)، وإشعارات تُرسل بلا انتظار. الطريقة جزء من القاعدة: حفظ الإعدادات نفسها يُظهر النافذة.
 */
const QUIET_OFFLINE = new Set([
  "GET /api/attendance/mine",
  "GET /api/auth/login-employees",
  "GET /api/central-host/auth/me",
  "GET /api/central-host/devices/current",
  "GET /api/central-host/status",
  "GET /api/customers/membership-routing",
  "GET /api/device-settings/current",
  "GET /api/license-gate",
  "GET /api/membership/config",
  "GET /api/payroll/mine/summary",
  "GET /api/pos/cash-session/current",
  "GET /api/pos/credit-collections/enabled",
  "GET /api/pos/credit-reversals/enabled",
  "GET /api/pos/credit-sales/enabled",
  "GET /api/pos/wifi",
  "GET /api/quick-items/current",
  "GET /api/setup/status",
  "POST /api/auth/logout",
  "POST /api/central-host/auth/login",
  "POST /api/central-host/auth/logout",
  "POST /api/central-host/passkey/login/options",
  "POST /api/diagnostics/events",
  "POST /api/pos/membership-verifications/cancel-sale",
]);

export function quietOffline(url: string, method: string): boolean {
  const path = url.startsWith("http") ? new URL(url).pathname : url.split("?")[0];
  return QUIET_OFFLINE.has(`${method} ${path}`);
}

export function handledOffline(url: string): boolean {
  const path = url.startsWith("http") ? new URL(url).pathname : url.split("?")[0];
  return HANDLED_OFFLINE.some((prefix) => path === prefix || path.startsWith(`${prefix}/`) || path.startsWith(`${prefix}?`));
}

/** يطلب إظهار النافذة: السبب بجملة واضحة (ما الذي يحتاج الاتصال ولماذا). */
export function requireOnline(reason: string = DEFAULT_ONLINE_REASON): void {
  window.dispatchEvent(new CustomEvent<string>(EVENT, { detail: reason }));
}

/** النافذة العامة لطلب فشل: لا تظهر فوق شاشة تعمل دون اتصال (البيع)، فلا شيء مطلوب من البائع. */
function announce(reason: string = DEFAULT_ONLINE_REASON): void {
  if (!screenWorksOffline()) requireOnline(reason);
}

/** نافذة «تحتاج اتصالاً»: تُركَّب مرة واحدة في واجهة الجهاز التابع. */
export function OnlineRequiredHost() {
  const [reason, setReason] = useState<string | null>(null);
  useEffect(() => {
    const show = (event: Event) => setReason((event as CustomEvent<string>).detail || DEFAULT_ONLINE_REASON);
    window.addEventListener(EVENT, show);
    return () => window.removeEventListener(EVENT, show);
  }, []);
  return reason ? <FailureDialog title={ONLINE_REQUIRED_TITLE} message={reason} onClose={() => setReason(null)} /> : null;
}

const STALLED_MS = 6000;
const STALLED = "stalled";

/** انقطاع عابر (إعادة تشغيل الموقع عند النشر نحو 10 ثوانٍ): قراءة المستخدم تُعاد بصمت بهذه المهل قبل أي نافذة. */
const RETRY_DELAYS_MS = [1000, 2000, 4000, 5000];
/** رد الخادم خلال هذه المدة: الانقطاع جديد وقد يكون عابراً. أقدم منها: انقطاع معروف، يُخبَر المستخدم فوراً. */
const RECENT_CONTACT_MS = 60_000;

function pause(ms: number, signal: AbortSignal | null | undefined): Promise<void> {
  return new Promise((resolve, reject) => {
    const stop = () => {
      window.clearTimeout(timer);
      reject(new DOMException("aborted", "AbortError"));
    };
    const timer = window.setTimeout(() => {
      signal?.removeEventListener("abort", stop);
      resolve();
    }, ms);
    if (signal?.aborted) stop();
    else signal?.addEventListener("abort", stop, { once: true });
  });
}

/**
 * شبكة ضعيفة أو Wi-Fi بلا إنترنت: الطلب لا يفشل بل يبقى معلقاً دقائق. بعد 6 ثوانٍ يُفحص الموقع؛
 * إن لم يرد، ولم يصل رد على أي طلب آخر في هذه الأثناء، يُعدّ الطلب منقطعاً فتكمل الشاشة من المحفوظ، وإن رد يُنتظر الطلب كالمعتاد.
 * للقراءة والبيع وإرسال الطابور في الخلفية: كلها تُعاد بالمعرّف نفسه بلا تكرار، أما حفظ آخر فلا يُقطع حتى لا يُحفظ مرتين.
 */
async function cutWhenStalled(input: RequestInfo | URL, init: RequestInit | undefined, method: string, send: typeof fetch): Promise<Response> {
  const sale = method === "POST" && requestUrl(input).split("?")[0].endsWith("/api/pos/checkout");
  if (method !== "GET" && !sale && !isBackgroundRequest(input, init) && !quietOffline(requestUrl(input), method)) return send(input, init);
  // الطلب المقطوع يُلغى فعلاً: المتصفح يسمح بعدد محدود من الطلبات المفتوحة، والمعلّق منها يحبس ما بعده.
  const controller = new AbortController();
  const outer = init?.signal;
  const forward = () => controller.abort(outer?.reason);
  if (outer?.aborted) forward();
  outer?.addEventListener("abort", forward, { once: true });
  let timer = 0;
  let finished = false;
  const stalled = new Promise<never>((_, reject) => {
    let waitingSince = Date.now();
    const check = async () => {
      // خط مزدحم أو تقرير بطيء: رد على أي طلب آخر أثناء الانتظار دليل أن الشبكة تعمل، ولو تأخر الفحص نفسه.
      const since = waitingSince;
      waitingSince = Date.now();
      const reachable = reachedSince(since) || await probeHealth().catch(() => false) || reachedSince(since);
      if (finished) return;
      if (reachable) timer = window.setTimeout(() => void check(), STALLED_MS);
      else {
        reject(new TypeError(STALLED));
        controller.abort();
      }
    };
    timer = window.setTimeout(() => void check(), STALLED_MS);
  });
  try {
    return await Promise.race([send(input, { ...init, signal: controller.signal }), stalled]);
  } finally {
    finished = true;
    window.clearTimeout(timer);
  }
}

/**
 * يراقب طلبات /api للجهاز التابع: كل رد من الخادم يعني «متصل»، وكل انقطاع يعني «دون اتصال».
 * طلب بدأه المستخدم (بعد ضغطة أو كتابة) وانقطع ⇒ نافذة «تحتاج اتصالاً» بدل رسالة متصفح غامضة؛
 * طلبات التحميل والاستطلاع في الخلفية لا تُظهرها. يعيد دالة الإزالة.
 */
export function installOfflineGuard(): () => void {
  // التطبيق يركّبها عند الفتح والجهاز التابع بعد الدخول: مراقبة واحدة تبقى حتى يزيلها الاثنان.
  guardUsers += 1;
  removeGuard ??= wrapFetch();
  let removed = false;
  return () => {
    if (removed) return;
    removed = true;
    guardUsers -= 1;
    if (guardUsers > 0) return;
    removeGuard?.();
    removeGuard = null;
  };
}

let guardUsers = 0;
let removeGuard: (() => void) | null = null;

function wrapFetch(): () => void {
  const original = window.fetch;
  const wrapped: typeof window.fetch = async (input, init) => {
    const api = isApiRequest(input);
    const method = (init?.method ?? (input instanceof Request ? input.method : "GET")).toUpperCase();
    // يُقرأ عند بدء الطلب: طلب بدأه المستخدم (ضغطة حفظ، فتح شاشة) لا تحميل في الخلفية.
    const byUser = api && !isBackgroundRequest(input, init) && !isRunningInBackground() && isUserInitiatedNow() && !handledOffline(requestUrl(input))
      && !quietOffline(requestUrl(input), method);
    if (!api && !requestUrl(input).includes("/health")) return original(input, init);
    const mayRetry = byUser && method === "GET" && reachedSince(Date.now() - RECENT_CONTACT_MS);
    for (let attempt = 0; ; attempt += 1) {
      const retry = mayRetry && attempt < RETRY_DELAYS_MS.length && navigator.onLine !== false;
      try {
        const response = api
          ? await cutWhenStalled(input, init, method, original)
          : await original(input, init);
        if (!isGatewayFailure(response.status)) {
          reportReachable();
          return response;
        }
        reportUnreachable();
        if (!retry) {
          if (byUser) announce(response.status === 502 ? SITE_RESTARTING_REASON : DEFAULT_ONLINE_REASON);
          return response;
        }
      } catch (error) {
        // إلغاء مقصود (AbortController) ليس انقطاعاً.
        if (error instanceof DOMException && error.name === "AbortError") throw error;
        reportUnreachable();
        // المعلّق انتُظر 11 ثانية وفُحص الموقع: لا فائدة من إعادته.
        if (!retry || (error instanceof TypeError && error.message === STALLED)) {
          if (byUser) announce();
          throw error;
        }
      }
      await pause(RETRY_DELAYS_MS[attempt], init?.signal);
    }
  };
  window.fetch = wrapped;
  return () => {
    if (window.fetch === wrapped) window.fetch = original;
  };
}
