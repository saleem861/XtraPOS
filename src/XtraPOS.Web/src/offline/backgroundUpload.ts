import { deviceHeaders } from "../api/client";
import type { DeviceSession } from "../types/setup";
import { offlineStore } from "./store";

/**
 * «رفع المحفوظ في الخلفية» (21 ديسمبر 2026): ما حُفظ دون اتصال يُرسل للمركز من عامل الخدمة (public/sw-outbox.js)
 * فور عودة الشبكة، ولو أُغلقت شاشة البرنامج، ما دام المتصفح (Chrome/Edge) يعمل على الحاسوب.
 * هنا ما تحتاجه الصفحة لذلك: حفظ بيانات الجهاز وإذن الرفع في IndexedDB (يقرأها العامل)، وطلب «مزامنة في الخلفية»،
 * وقفل مشترك يمنع الصفحة والعامل من إرسال الطابور معاً.
 */
export const SYNC_TAG = "vellpos-outbox";
export const PERIODIC_TAG = "vellpos-outbox-periodic";
export const LOCK_NAME = "vellpos-outbox";
export const DEVICE_KEY = "background:device";
export const GRANT_KEY = "background:grant";
export const CHANGED_MESSAGE = "vellpos-outbox-changed";

export interface BackgroundDevice {
  deviceId: string;
  deviceToken: string;
}

export interface UploadGrant {
  grant: string;
  expiresAt: string;
  userId?: string;
}

/** بيانات الجهاز التابع لعامل الخدمة (الصفحة تحفظها في localStorage، والعامل لا يقرأ إلا IndexedDB). */
export async function saveBackgroundDevice(session: DeviceSession): Promise<void> {
  if (!session.follower) return;
  const store = offlineStore();
  const known = await store.get<BackgroundDevice>("meta", DEVICE_KEY);
  if (known?.deviceId === session.deviceId && known.deviceToken === session.deviceToken) return;
  await store.put<BackgroundDevice>("meta", DEVICE_KEY, { deviceId: session.deviceId, deviceToken: session.deviceToken });
}

/**
 * إذن الرفع من المركز (7 أيام لهذا الجهاز والموظف الداخل متصلاً). يُجدَّد كلما كان الدخول متصلاً؛
 * إن رفض المركز (دخول دون اتصال، لا كوكي) يبقى الإذن السابق.
 */
export async function refreshUploadGrant(session: DeviceSession, fetcher: typeof fetch = fetch): Promise<boolean> {
  if (!session.follower) return false;
  const response = await fetcher("/api/auth/offline-upload-grant", {
    method: "POST",
    credentials: "include",
    headers: { ...deviceHeaders(session), "X-XtraPOS-Background": "1" },
  });
  if (!response.ok) return false;
  const body = (await response.json()) as Partial<UploadGrant>;
  if (typeof body.grant !== "string" || typeof body.expiresAt !== "string") return false;
  await offlineStore().put<UploadGrant>("meta", GRANT_KEY, { grant: body.grant, expiresAt: body.expiresAt, userId: body.userId });
  return true;
}

/** رأس إذن الرفع لطلبات الطابور (يُستعمل حين لا يكون كوكي الدخول صالحاً). */
export async function uploadGrantHeaders(now = new Date()): Promise<Record<string, string>> {
  const saved = await offlineStore().get<UploadGrant>("meta", GRANT_KEY).catch(() => undefined);
  if (!saved || Date.parse(saved.expiresAt) <= now.getTime()) return {};
  return { "X-Offline-Upload-Grant": saved.grant };
}

type SyncRegistration = ServiceWorkerRegistration & {
  sync?: { register(tag: string): Promise<void> };
  periodicSync?: { register(tag: string, options: { minInterval: number }): Promise<void> };
};

function workerReady(): Promise<SyncRegistration> | null {
  if (typeof navigator === "undefined" || !("serviceWorker" in navigator) || !navigator.serviceWorker) return null;
  // ready لا ينتهي إن لم يُسجّل عامل (وضع التطوير): لا ننتظره أكثر من 5 ثوانٍ.
  return Promise.race([
    navigator.serviceWorker.ready as Promise<SyncRegistration>,
    new Promise<never>((_, reject) => setTimeout(() => reject(new Error("no service worker")), 5000)),
  ]);
}

/** يطلب من المتصفح أن يوقظ عامل الخدمة ليرسل الطابور حين تعود الشبكة (Chrome/Edge). */
export async function requestBackgroundSync(): Promise<boolean> {
  const ready = workerReady();
  if (!ready) return false;
  try {
    const registration = await ready;
    if (!registration.sync) return false;
    await registration.sync.register(SYNC_TAG);
    // محاولة دورية إضافية حيث يسمح المتصفح (برنامج مثبّت)؛ لا يضر إن رُفضت.
    await registration.periodicSync?.register(PERIODIC_TAG, { minInterval: 15 * 60_000 }).catch(() => undefined);
    return true;
  } catch {
    return false;
  }
}

/** حين يرسل عامل الخدمة شيئاً من الطابور: تُحدَّث أعداد «ينتظر الإرسال» في الصفحة المفتوحة. */
export function listenForBackgroundUpload(onChange: () => void): () => void {
  if (typeof navigator === "undefined" || !navigator.serviceWorker) return () => undefined;
  const handler = (event: MessageEvent) => {
    if ((event.data as { type?: string } | null)?.type === CHANGED_MESSAGE) onChange();
  };
  navigator.serviceWorker.addEventListener("message", handler);
  return () => navigator.serviceWorker.removeEventListener("message", handler);
}

type LockManagerLike = { request<T>(name: string, callback: () => Promise<T>): Promise<T> };

/** قفل الطابور المشترك بين الصفحات وعامل الخدمة (Web Locks)؛ حيث لا يوجد يُنفَّذ مباشرة. */
export function withOutboxLock<T>(action: () => Promise<T>): Promise<T> {
  const locks = typeof navigator === "undefined" ? undefined : (navigator as Navigator & { locks?: LockManagerLike }).locks;
  return locks ? locks.request(LOCK_NAME, action) : action();
}
