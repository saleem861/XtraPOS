import { preloadScanner } from "../scan/codeScanner";

/**
 * تجهيز الجهاز التابع (أندرويد خاصة) ليفتح ويعمل دون اتصال (21 ديسمبر 2026):
 * - تخزين دائم: لا يمسح المتصفح الأصناف والفواتير المحفوظة حين تمتلئ ذاكرة الهاتف.
 * - صفحة البرنامج وملفاتها محفوظة من أول فتح (عامل الخدمة لا يرى الفتح الأول).
 */

/** يطلب تخزيناً لا يمسحه المتصفح. يمنحه Chrome بلا سؤال للتطبيق المثبّت أو الموقع المستعمل كثيراً. */
export async function requestPersistentStorage(storage: StorageManager | undefined = typeof navigator === "undefined" ? undefined : navigator.storage): Promise<boolean> {
  try {
    if (!storage?.persist) return false;
    return (await storage.persisted?.()) || (await storage.persist());
  } catch {
    return false;
  }
}

/** ملفات البرنامج التي حمّلتها الصفحة (الخطوط والأيقونات ليست مذكورة في الصفحة نفسها). */
function loadedFiles(): string[] {
  if (typeof performance === "undefined" || !performance.getEntriesByType) return [];
  return [...new Set(performance.getEntriesByType("resource")
    .map((entry) => new URL(entry.name, window.location.href))
    .filter((url) => url.origin === window.location.origin && /^\/(assets|icons)\//.test(url.pathname))
    .map((url) => url.pathname))];
}

/** يحفظ صفحة البرنامج وملفاتها على الجهاز. false: لا عامل خدمة، أو لم يكتمل الحفظ. */
export async function saveAppShell(): Promise<boolean> {
  if (typeof navigator === "undefined" || !navigator.serviceWorker) return false;
  const registration = await navigator.serviceWorker.ready;
  const worker = registration.active;
  if (!worker) return false;
  // قارئ الباركود بالكاميرا يُحمَّل عند أول مسح فقط: يُحمَّل الآن ليعمل دون اتصال.
  await preloadScanner().catch(() => undefined);
  return new Promise<boolean>((resolve) => {
    const channel = new MessageChannel();
    const timer = window.setTimeout(() => resolve(false), 60_000);
    channel.port1.onmessage = (event: MessageEvent) => {
      window.clearTimeout(timer);
      channel.port1.close();
      resolve(Boolean((event.data as { ok?: boolean } | null)?.ok));
    };
    worker.postMessage({ type: "vellpos-save-app", files: loadedFiles() }, [channel.port2]);
  });
}
