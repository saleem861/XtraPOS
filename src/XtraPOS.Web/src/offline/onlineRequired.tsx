import { useEffect, useState } from "react";
import { FailureDialog } from "../components/FailureDialog";
import { isApiRequest, isBackgroundRequest, isUserInitiatedNow, requestUrl } from "../components/waitingActivity";
import { isGatewayFailure, reportReachable, reportUnreachable } from "./connection";

/**
 * قاعدة المالك (21 ديسمبر 2026): إن طلب المستخدم عملية أو جلسة تحتاج بيانات غير محفوظة على الجهاز،
 * أو تحتاج المركز (إغلاق شيفت، تقارير، أول دخول...)، يُخبَر بوضوح أنها تحتاج اتصالاً.
 */
export const ONLINE_REQUIRED_TITLE = "هذه العملية تحتاج اتصالاً بالمركز";
export const DEFAULT_ONLINE_REASON = "لا اتصال بالإنترنت أو بالمركز الآن، وهذه العملية لا تعمل من البيانات المحفوظة على الجهاز. تأكد من الاتصال ثم أعد المحاولة.";

const EVENT = "vellpos-online-required";

/**
 * مسارات لها عمل دون اتصال (البيع، الأصناف، التسعير، الزبائن، الجرد، التحويلات، توجيه التحقق):
 * شاشاتها تحفظ على الجهاز أو تُظهر النافذة بنفسها بسبب محدد، فلا تُظهرها المراقبة العامة مرة ثانية.
 */
const HANDLED_OFFLINE = [
  "/api/pos/checkout",
  "/api/items",
  "/api/pricing",
  "/api/customers",
  "/api/inventory",
  "/api/transfers",
  "/api/pos/membership-routing",
];

export function handledOffline(url: string): boolean {
  const path = url.startsWith("http") ? new URL(url).pathname : url.split("?")[0];
  return HANDLED_OFFLINE.some((prefix) => path === prefix || path.startsWith(`${prefix}/`) || path.startsWith(`${prefix}?`));
}

/** يطلب إظهار النافذة: السبب بجملة واضحة (ما الذي يحتاج الاتصال ولماذا). */
export function requireOnline(reason: string = DEFAULT_ONLINE_REASON): void {
  window.dispatchEvent(new CustomEvent<string>(EVENT, { detail: reason }));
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

/**
 * يراقب طلبات /api للجهاز التابع: كل رد من الخادم يعني «متصل»، وكل انقطاع يعني «دون اتصال».
 * طلب بدأه المستخدم (بعد ضغطة أو كتابة) وانقطع ⇒ نافذة «تحتاج اتصالاً» بدل رسالة متصفح غامضة؛
 * طلبات التحميل والاستطلاع في الخلفية لا تُظهرها. يعيد دالة الإزالة.
 */
export function installOfflineGuard(): () => void {
  const original = window.fetch;
  const wrapped: typeof window.fetch = async (input, init) => {
    const api = isApiRequest(input);
    // يُقرأ عند بدء الطلب: طلب بدأه المستخدم (ضغطة حفظ، فتح شاشة) لا تحميل في الخلفية.
    const byUser = api && !isBackgroundRequest(input, init) && isUserInitiatedNow() && !handledOffline(requestUrl(input));
    if (!api && !requestUrl(input).includes("/health")) return original(input, init);
    try {
      const response = await original(input, init);
      if (isGatewayFailure(response.status)) {
        reportUnreachable();
        if (byUser) requireOnline();
      } else {
        reportReachable();
      }
      return response;
    } catch (error) {
      // إلغاء مقصود (AbortController) ليس انقطاعاً.
      if (error instanceof DOMException && error.name === "AbortError") throw error;
      reportUnreachable();
      if (byUser) requireOnline();
      throw error;
    }
  };
  window.fetch = wrapped;
  return () => {
    if (window.fetch === wrapped) window.fetch = original;
  };
}
