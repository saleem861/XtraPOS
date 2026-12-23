// «البطاقة بلا إنترنت» (المالك، 19 ديسمبر 2026): الزبون فتح بطاقته مرة والإنترنت متاح، فحفظ هاتفه وجه البطاقة
// ومفتاحها. بعدها يفتحها ببصمته بلا إنترنت، ويولّد الهاتف نفسه الرمز الذي يمسحه البائع (بادئة 9947، وقته من
// ساعة الهاتف). الرقم القصير (OTP) يصدره الموقع فلا يعمل بلا إنترنت. المطابق في الخادم: MembershipSignedCode.CreateOffline.
import type { WalletCardFace } from "../components/MembershipCardFace";
import { fromBase64Url } from "./passkey";
import { walletCardLength, walletCardPrefix, walletOfflineCodePrefix } from "./walletCard";

export const offlineCardKey = "vellpos-card-offline";
export const offlineCardCache = "vellpos-card-v1";
/** الرمز يتجدد كل دقيقة، وجهاز البيع يقبله خمس دقائق في الاتجاهين لفرق الساعات. */
export const offlineCodeSeconds = 60;

export interface OfflineCard {
  key: string;
  card: WalletCardFace;
  business?: string | null;
  icon?: string | null;
  /** مفتاح البصمة الذي فُتحت به البطاقة: لا يُقبل غيره بلا إنترنت. */
  credential?: string | null;
  /** بطاقة مفعّلة بكلمة سر: ما يتحقق به الهاتف من كلمة السر بلا إنترنت (ملح وتجزئة PBKDF2، لا الكلمة نفسها). */
  pin?: OfflinePin | null;
}

export interface OfflinePin {
  salt: string;
  hash: string;
}

/** معرّف البطاقة المفعّلة بكلمة سر (يصدره الموقع ويبقى في هذا الهاتف): فتحها يحتاجه مع كلمة السر. */
export const cardPasswordKey = "vellpos-card-password";

export function readCardPasswordId() {
  try {
    const id = localStorage.getItem(cardPasswordKey) ?? "";
    return id.startsWith("pw-") ? id : "";
  } catch {
    return "";
  }
}

export function saveCardPasswordId(id: string | null | undefined) {
  try {
    if (id) localStorage.setItem(cardPasswordKey, id);
    else localStorage.removeItem(cardPasswordKey);
  } catch {
    // بلا تخزين (تصفح خاص): البطاقة تظهر الآن فقط.
  }
}

/**
 * مفتاح هذا الهاتف: على هاتف بلا بصمة يدخل الزبون بلمسة دون كلمة سر (المالك، 23 ديسمبر 2026)، فتولّد الصفحة سراً عشوائياً
 * وتحفظه في الهاتف وترسله مكان كلمة السر. الهاتف نفسه هو الإثبات، ومعرّف البطاقة وحده لا يفتحها.
 */
export const cardSecretKey = "vellpos-card-secret";

export function newCardSecret() {
  return base64Url(crypto.getRandomValues(new Uint8Array(32)));
}

export function readCardSecret() {
  try {
    return localStorage.getItem(cardSecretKey) ?? "";
  } catch {
    return "";
  }
}

export function saveCardSecret(secret: string) {
  try {
    if (secret) localStorage.setItem(cardSecretKey, secret);
    else localStorage.removeItem(cardSecretKey);
  } catch {
    // بلا تخزين (تصفح خاص): البطاقة تظهر الآن فقط.
  }
}

function base64Url(bytes: Uint8Array) {
  let text = "";
  for (const byte of bytes) text += String.fromCharCode(byte);
  return btoa(text).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
}

async function pinHash(password: string, salt: ArrayBuffer) {
  const material = await crypto.subtle.importKey("raw", new TextEncoder().encode(password), "PBKDF2", false, ["deriveBits"]);
  return base64Url(new Uint8Array(await crypto.subtle.deriveBits({ name: "PBKDF2", hash: "SHA-256", salt, iterations: 100_000 }, material, 256)));
}

export async function makeOfflinePin(password: string): Promise<OfflinePin | null> {
  try {
    const salt = crypto.getRandomValues(new Uint8Array(16));
    return { salt: base64Url(salt), hash: await pinHash(password, salt.buffer) };
  } catch {
    return null;
  }
}

/** كلمة سر صاحب البطاقة بلا إنترنت: يتحقق منها الهاتف نفسه. */
export async function checkOfflinePin(saved: OfflineCard, password: string) {
  try {
    return Boolean(saved.pin?.salt && saved.pin.hash) && await pinHash(password, fromBase64Url(saved.pin!.salt)) === saved.pin!.hash;
  } catch {
    return false;
  }
}

const epoch = Date.UTC(2026, 0, 1);

export function readOfflineCard(): OfflineCard | null {
  try {
    const saved = JSON.parse(localStorage.getItem(offlineCardKey) ?? "null") as OfflineCard | null;
    return saved?.key && saved.card?.number?.length === walletCardLength && saved.card.number.startsWith(walletCardPrefix) ? saved : null;
  } catch {
    return null;
  }
}

export function saveOfflineCard(card: OfflineCard) {
  try {
    const before = readOfflineCard();
    const credential = card.credential ?? before?.credential ?? null;
    // كلمة السر تخص بطاقة بعينها: لا تُنقل إلى بطاقة أخرى حلّت محلها.
    const pin = card.pin ?? (before?.card.number === card.card.number ? before.pin ?? null : null);
    localStorage.setItem(offlineCardKey, JSON.stringify({ ...card, credential, pin }));
  } catch {
    // بلا تخزين (تصفح خاص): البطاقة تعمل مع الإنترنت فقط.
  }
}

/** الرمز الذي يمسحه البائع: 9947 + ثواني الإصدار منذ 2026 (9 خانات) + خانات البطاقة الإحدى عشرة + توقيع 10 خانات. */
export async function offlineCode(number: string, key: string, now: number) {
  const seconds = Math.floor((now - epoch) / 1000);
  if (number.length !== walletCardLength || !number.startsWith(walletCardPrefix) || seconds < 0 || seconds > 999_999_999) return "";
  const payload = walletOfflineCodePrefix + String(seconds).padStart(9, "0") + number.slice(walletCardPrefix.length, walletCardPrefix.length + 11);
  const secret = await crypto.subtle.importKey("raw", fromBase64Url(key), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const hash = await crypto.subtle.sign("HMAC", secret, new TextEncoder().encode(payload));
  const signature = new DataView(hash).getBigUint64(0, true) % BigInt(10_000_000_000);
  return payload + signature.toString().padStart(10, "0");
}

/** بصمة صاحب الهاتف بلا إنترنت: الهاتف نفسه يتحقق منها، ولا يُقبل إلا المفتاح الذي فُتحت به البطاقة. */
export async function confirmOwner(saved: OfflineCard) {
  try {
    const credential = await navigator.credentials.get({
      publicKey: {
        challenge: crypto.getRandomValues(new Uint8Array(32)),
        rpId: window.location.hostname,
        userVerification: "required",
        timeout: 60_000,
        ...(saved.credential ? { allowCredentials: [{ type: "public-key" as const, id: fromBase64Url(saved.credential) }] } : {}),
      },
    }) as PublicKeyCredential | null;
    if (!credential) return false;
    const flags = new Uint8Array((credential.response as AuthenticatorAssertionResponse).authenticatorData)[32] ?? 0;
    // البت الثالث (UV): الهاتف تحقق فعلاً من البصمة أو رمز القفل.
    return (flags & 0x04) !== 0;
  } catch {
    return false;
  }
}

/** يحفظ صفحة البطاقة وملفاتها في الهاتف حتى تفتح من الأيقونة بلا إنترنت (يقدّمها sw.js حين تنقطع الشبكة). */
export async function cacheCardShell() {
  try {
    if (typeof caches === "undefined") return;
    const cache = await caches.open(offlineCardCache);
    const files = new Set<string>();
    for (const entry of performance.getEntriesByType("resource")) {
      const url = new URL(entry.name, window.location.href);
      if (url.origin === window.location.origin && (url.pathname.startsWith("/assets/") || url.pathname.startsWith("/icons/"))) files.add(url.pathname);
    }
    document.querySelectorAll<HTMLScriptElement | HTMLLinkElement>('script[src], link[rel="stylesheet"][href], link[rel="modulepreload"][href]').forEach((element) => {
      const url = new URL(element instanceof HTMLScriptElement ? element.src : element.href, window.location.href);
      if (url.origin === window.location.origin && url.pathname.startsWith("/assets/")) files.add(url.pathname);
    });
    const page = await fetch("/membership/card", { credentials: "same-origin", cache: "no-store" });
    if (page.ok) await cache.put("/membership/card", page);
    await Promise.all([...files].map(async (file) => {
      if (await cache.match(file)) return;
      const response = await fetch(file, { credentials: "same-origin" });
      if (response.ok) await cache.put(file, response);
    }));
    // ملفات إصدار سابق من الموقع لا حاجة لها.
    for (const request of await cache.keys()) {
      const path = new URL(request.url).pathname;
      if (path !== "/membership/card" && !files.has(path)) await cache.delete(request);
    }
  } catch {
    // بلا تخزين مؤقت: البطاقة تفتح مع الإنترنت فقط.
  }
}
