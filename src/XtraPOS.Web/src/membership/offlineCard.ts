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
    const credential = card.credential ?? readOfflineCard()?.credential ?? null;
    localStorage.setItem(offlineCardKey, JSON.stringify({ ...card, credential }));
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
