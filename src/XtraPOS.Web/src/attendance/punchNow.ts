/**
 * «ابصم على جوالك»: ضغطة على الإشعار تفتح البرنامج على تأكيد الحضور مباشرة.
 * يصل الطلب من عامل الخدمة (البرنامج مفتوح) أو من ‎?punch=1‎ (كان مغلقاً)، وينتظر حتى يدخل الموظف.
 */
const PARAM = "punch";
const VALID_MS = 10 * 60_000;
/** عنوان إشعار الدوام في sw.js. */
const TAG = "vellpos-attendance";

let askedAt = 0;
const listeners = new Set<() => void>();
const emit = () => { for (const listener of listeners) listener(); };

export function requestPunch() {
  askedAt = Date.now();
  emit();
}

export function punchRequested(): boolean {
  return askedAt > 0 && Date.now() - askedAt < VALID_MS;
}

export function closePunch() {
  askedAt = 0;
  emit();
}

export function subscribePunch(listener: () => void) {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

/** بعد التسجيل لا يبقى الإشعار في شريط الجوال. */
export function clearPunchNotification() {
  void navigator.serviceWorker?.getRegistration?.()
    .then(async (registration) => { for (const shown of (await registration?.getNotifications({ tag: TAG })) ?? []) shown.close(); })
    .catch(() => undefined);
}

export function listenForPunch() {
  const url = new URL(window.location.href);
  if (url.searchParams.has(PARAM)) {
    url.searchParams.delete(PARAM);
    window.history.replaceState(window.history.state, "", url.pathname + url.search + url.hash);
    requestPunch();
  }
  navigator.serviceWorker?.addEventListener?.("message", (event) => { if (event.data?.type === "vellpos-punch") requestPunch(); });
}
