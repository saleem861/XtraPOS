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
  /** غير موجودين لمن لم يكتب كلمة مروره على هذا الجهاز (دخل بالبصمة، أو كان داخلاً قبل هذه الميزة). */
  salt?: string;
  hash?: string;
  /** بصمات الجهاز (WebAuthn) التي دخل بها هذا المستخدم متصلاً. */
  passkeys?: string[];
  /** آخر مرة أكّد فيها المركز هذا المستخدم. */
  confirmedAt: string;
}

export type OfflineLoginResult =
  | { outcome: "ok"; user: CurrentUser }
  | { outcome: "unknown" }
  | { outcome: "wrongPassword" }
  | { outcome: "noPassword" }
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
  const hash = await derive(password, salt);
  const store = offlineStore();
  const known = await store.get<OfflineUser>("users", userKey(deviceId, user.userId));
  const record: OfflineUser = { keys, user, salt: toBase64(salt), hash, passkeys: known?.passkeys, confirmedAt: now.toISOString() };
  await store.put("users", userKey(deviceId, user.userId), record);
}

/** بعد دخول ناجح بالبصمة على المركز (أو تفعيلها): يفتح المستخدم نفسه دون اتصال بالبصمة نفسها. كلمة المرور المحفوظة تبقى. */
export async function rememberPasskeyLogin(deviceId: string, credentialId: string, user: CurrentUser, now = new Date()): Promise<void> {
  const store = offlineStore();
  const key = userKey(deviceId, user.userId);
  const known = await store.get<OfflineUser>("users", key);
  await store.put<OfflineUser>("users", key, {
    ...known,
    keys: known?.keys ?? [loginKey(user.username)],
    user,
    passkeys: [...new Set([...(known?.passkeys ?? []), credentialId])],
    confirmedAt: now.toISOString(),
  });
}

/** البصمات التي يُقبل بها الدخول دون اتصال على هذا الجهاز الآن (لم تمضِ 7 أيام على تأكيد أصحابها). */
export async function offlinePasskeys(deviceId: string, now = new Date()): Promise<{ credentialId: string; user: CurrentUser }[]> {
  const store = offlineStore();
  const found: { credentialId: string; user: CurrentUser }[] = [];
  for (const id of await store.keys("users")) {
    if (!id.startsWith(`${deviceId}:`)) continue;
    const record = await store.get<OfflineUser>("users", id);
    if (!record || !stillConfirmed(record, now)) continue;
    for (const credentialId of record.passkeys ?? []) found.push({ credentialId, user: record.user });
  }
  return found;
}

function stillConfirmed(record: OfflineUser, now: Date): boolean {
  const age = now.getTime() - Date.parse(record.confirmedAt);
  return Number.isFinite(age) && age <= OFFLINE_LOGIN_DAYS * 86_400_000;
}

/** المركز أكّد المستخدم (قراءة «من أنا» نجحت): تتجدد مدة الدخول دون اتصال وتُحدَّث صلاحياته. */
export async function confirmUserOnline(deviceId: string, user: CurrentUser, now = new Date()): Promise<void> {
  const store = offlineStore();
  const key = userKey(deviceId, user.userId);
  const record = await store.get<OfflineUser>("users", key);
  // داخل ومؤكَّد من المركز بلا سجل محفوظ: يُفتح له البرنامج دون اتصال ما دام داخلاً (بلا دخول بكلمة مرور).
  await store.put<OfflineUser>("users", key, { ...record, keys: record?.keys ?? [loginKey(user.username)], user, confirmedAt: now.toISOString() });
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
    if (!stillConfirmed(record, now)) return { outcome: "expired" };
    if (!record.salt || !record.hash) return { outcome: "noPassword" };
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
    case "noPassword":
      return "لا اتصال بالمركز، ولم تُكتب كلمة مرور هذا المستخدم على هذا الجهاز من قبل وهو متصل. ادخل بالبصمة إن كانت مفعّلة، أو حين يعود الاتصال.";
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
  return record && stillConfirmed(record, now) ? record.user : null;
}
