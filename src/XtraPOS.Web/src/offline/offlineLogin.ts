import type { CurrentUser } from "../types/setup";
import { offlineStore } from "./store";

/**
 * الدخول دون اتصال على الجهاز التابع: فقط لمستخدم دخل على هذا الجهاز وهو متصل.
 * يُحفظ «بصمة» من كلمة المرور خاصة بهذا الجهاز (PBKDF2-SHA256 بملح عشوائي)، لا كلمة المرور ولا بصمة الخادم.
 * تنتهي إن مضت 7 أيام بلا اتصال بالمركز، وتُحذف إن رفض المركز دخول المستخدم.
 */
export const OFFLINE_LOGIN_DAYS = 7;
const ITERATIONS = 150_000;

export interface OfflineUser {
  /** الاسم أو رقم الموظف كما يُكتب في شاشة الدخول (بأحرف صغيرة). */
  keys: string[];
  user: CurrentUser;
  salt: string;
  hash: string;
  /** آخر مرة أكّد فيها المركز هذا المستخدم. */
  confirmedAt: string;
}

export type OfflineLoginResult =
  | { outcome: "ok"; user: CurrentUser }
  | { outcome: "unknown" }
  | { outcome: "wrongPassword" }
  | { outcome: "expired" };

const userKey = (deviceId: string, userId: string) => `${deviceId}:${userId}`;

export function loginKey(value: string): string {
  return value.trim().toLocaleLowerCase();
}

function toBase64(bytes: Uint8Array): string {
  let text = "";
  for (const byte of bytes) text += String.fromCharCode(byte);
  return btoa(text);
}

function fromBase64(text: string): Uint8Array {
  return Uint8Array.from(atob(text), (char) => char.charCodeAt(0));
}

async function derive(password: string, salt: Uint8Array): Promise<string> {
  const key = await crypto.subtle.importKey("raw", new TextEncoder().encode(password), "PBKDF2", false, ["deriveBits"]);
  const bits = await crypto.subtle.deriveBits({ name: "PBKDF2", hash: "SHA-256", salt: salt as BufferSource, iterations: ITERATIONS }, key, 256);
  return toBase64(new Uint8Array(bits));
}

function sameText(a: string, b: string): boolean {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let index = 0; index < a.length; index += 1) diff |= a.charCodeAt(index) ^ b.charCodeAt(index);
  return diff === 0;
}

/** بعد دخول ناجح على المركز: تُحفظ البصمة والمستخدم وصلاحياته لهذا الجهاز. */
export async function rememberOnlineLogin(deviceId: string, typed: string, password: string, user: CurrentUser, now = new Date()): Promise<void> {
  const salt = crypto.getRandomValues(new Uint8Array(16));
  const keys = [...new Set([loginKey(typed), loginKey(user.username)].filter(Boolean))];
  const record: OfflineUser = { keys, user, salt: toBase64(salt), hash: await derive(password, salt), confirmedAt: now.toISOString() };
  await offlineStore().put("users", userKey(deviceId, user.userId), record);
}

/** المركز أكّد المستخدم (قراءة «من أنا» نجحت): تتجدد مدة الدخول دون اتصال وتُحدَّث صلاحياته. */
export async function confirmUserOnline(deviceId: string, user: CurrentUser, now = new Date()): Promise<void> {
  const store = offlineStore();
  const key = userKey(deviceId, user.userId);
  const record = await store.get<OfflineUser>("users", key);
  if (!record) return;
  await store.put("users", key, { ...record, user, confirmedAt: now.toISOString() });
}

/** المركز رفض دخول هذا الاسم (كلمة مرور خاطئة، موقوف...): لا دخول دون اتصال به بعد الآن. */
export async function forgetOfflineLogin(deviceId: string, typed: string): Promise<void> {
  const store = offlineStore();
  const key = loginKey(typed);
  for (const id of await store.keys("users")) {
    if (!id.startsWith(`${deviceId}:`)) continue;
    const record = await store.get<OfflineUser>("users", id);
    if (record?.keys.includes(key)) await store.delete("users", id);
  }
}

export async function offlineLogin(deviceId: string, typed: string, password: string, now = new Date()): Promise<OfflineLoginResult> {
  const store = offlineStore();
  const key = loginKey(typed);
  for (const id of await store.keys("users")) {
    if (!id.startsWith(`${deviceId}:`)) continue;
    const record = await store.get<OfflineUser>("users", id);
    if (!record?.keys.includes(key)) continue;
    const age = now.getTime() - Date.parse(record.confirmedAt);
    if (!Number.isFinite(age) || age > OFFLINE_LOGIN_DAYS * 86_400_000) return { outcome: "expired" };
    const hash = await derive(password, fromBase64(record.salt));
    return sameText(hash, record.hash) ? { outcome: "ok", user: record.user } : { outcome: "wrongPassword" };
  }
  return { outcome: "unknown" };
}

/** رسالة واضحة لكل نتيجة فشل. */
export function offlineLoginMessage(result: Exclude<OfflineLoginResult, { outcome: "ok" }>): string {
  switch (result.outcome) {
    case "wrongPassword":
      return "كلمة المرور غير صحيحة.";
    case "expired":
      return `لا اتصال بالمركز، ومضى أكثر من ${OFFLINE_LOGIN_DAYS} أيام على آخر اتصال لهذا المستخدم على هذا الجهاز. اتصل بالإنترنت ثم سجّل الدخول.`;
    default:
      return "لا اتصال بالمركز، وهذا المستخدم لم يدخل على هذا الجهاز من قبل وهو متصل. أول دخول يحتاج اتصالاً.";
  }
}

const SIGNED_IN = "signedIn";

/** المستخدم الداخل حالياً على هذا الجهاز: يُفتح البرنامج به دون اتصال بعد إعادة التحميل، حتى يسجّل خروجه. */
export async function saveSignedIn(deviceId: string, userId: string | null): Promise<void> {
  const store = offlineStore();
  if (userId) await store.put("meta", `${SIGNED_IN}:${deviceId}`, userId);
  else await store.delete("meta", `${SIGNED_IN}:${deviceId}`);
}

export async function signedInOffline(deviceId: string, now = new Date()): Promise<CurrentUser | null> {
  const store = offlineStore();
  const userId = await store.get<string>("meta", `${SIGNED_IN}:${deviceId}`);
  if (!userId) return null;
  const record = await store.get<OfflineUser>("users", userKey(deviceId, userId));
  if (!record) return null;
  const age = now.getTime() - Date.parse(record.confirmedAt);
  return Number.isFinite(age) && age <= OFFLINE_LOGIN_DAYS * 86_400_000 ? record.user : null;
}
