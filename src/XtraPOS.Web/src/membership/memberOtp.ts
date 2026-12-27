// عضوية الزبون في تطبيق VELLPOS (المالك 25 ديسمبر 2026): يمسح رمز المحل؛ مع الإنترنت تُفتح رسالة واتساب جاهزة، ودونه
// يظهر رمز OTP يكتبه البائع. لا حساب ولا كلمة سر. أول رسالة تربط الهاتف: يستلم مفتاحاً خاصاً برقم صاحبه عند ذلك المحل،
// وبه يحسب الرمز بلا إنترنت. المطابق في الخادم: src/XtraPOS.Api/Customers/WhatsAppAppOtp.cs.

export interface MemberCard {
  business: string;
  shop: string | null;
  phone: string;
  key: string;
}

export const memberCardsKey = "vellpos-member-cards";
const pendingKey = "vellpos-member-pending";
/** الموقع يحفظ ربط الرسالة يوماً، فيُسأل عنه عند كل فتح خلاله. */
const pendingLifetimeMs = 24 * 60 * 60 * 1000;
export const otpStepSeconds = 60;
const alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

function read<T>(key: string): T | null {
  try {
    return JSON.parse(localStorage.getItem(key) ?? "null") as T | null;
  } catch {
    return null;
  }
}

function write(key: string, value: unknown) {
  try {
    if (value === null) localStorage.removeItem(key);
    else localStorage.setItem(key, JSON.stringify(value));
  } catch {
    // بلا تخزين: التحقق بالرسالة يعمل، ورمز OTP لا يُحفظ له مفتاح.
  }
}

export function readMemberCards(): MemberCard[] {
  const cards = read<MemberCard[]>(memberCardsKey);
  return Array.isArray(cards) ? cards.filter((card) => card?.business && card.key && card.phone) : [];
}

/** رمز المحل كما على شاشة الزبون: رابط wa.me فيه كود VP. غيره null. */
export function shopWhatsAppLink(text: string): { number: string; message: string } | null {
  let url: URL;
  try {
    url = new URL(text.trim());
  } catch {
    return null;
  }
  const number = url.pathname.slice(1);
  const message = url.searchParams.get("text") ?? "";
  return url.protocol === "https:" && url.hostname === "wa.me" && /^\d{8,15}$/.test(number) && /\bVP-[A-HJ-NP-Z2-9]{8}\b/.test(message) ? { number, message } : null;
}

function hex(bytes: Uint8Array) {
  return [...bytes].map((value) => value.toString(16).padStart(2, "0")).join("");
}

/** بصمة سر الهاتف التي تُكتب في الرسالة؛ السر نفسه لا يخرج إلا لموقعنا. */
export async function appCodeOf(secret: string): Promise<string> {
  const hash = new Uint8Array(await crypto.subtle.digest("SHA-256", new TextEncoder().encode(secret)));
  return "VA-" + [...hash.slice(0, 12)].map((value) => alphabet[value % alphabet.length]).join("");
}

/** رابط واتساب للرمز الممسوح، ومعه بصمة هذا الهاتف ليُربط برقم صاحبه. */
export async function memberMessageLink(link: { number: string; message: string }): Promise<string> {
  const secret = hex(crypto.getRandomValues(new Uint8Array(32)));
  write(pendingKey, { secret, at: Date.now() });
  return `https://wa.me/${link.number}?text=${encodeURIComponent(`${link.message}\n${await appCodeOf(secret)}`)}`;
}

export function memberPending(): boolean {
  const pending = read<{ secret: string; at: number }>(pendingKey);
  return Boolean(pending?.secret) && Date.now() - pending!.at < pendingLifetimeMs;
}

/** يسأل الموقع هل وصلت الرسالة. البطاقة عند وصولها، وإلا null. */
export async function claimMemberCard(): Promise<MemberCard | null> {
  const pending = read<{ secret: string; at: number }>(pendingKey);
  if (!pending?.secret || !memberPending()) return null;
  try {
    const response = await fetch("/api/membership/whatsapp/app-link", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ secret: pending.secret }),
      signal: AbortSignal.timeout(8000),
    });
    if (response.status !== 200) return null;
    const card = await response.json() as MemberCard;
    if (!card.business || !card.key || !card.phone) return null;
    write(memberCardsKey, [card, ...readMemberCards().filter((other) => other.business !== card.business)]);
    // مسح أحدث أثناء الانتظار يبقى منتظراً.
    if (read<{ secret: string }>(pendingKey)?.secret === pending.secret) write(pendingKey, null);
    return card;
  } catch {
    return null;
  }
}

export async function memberOtp(key: string, nowMs: number): Promise<string> {
  const raw = Uint8Array.from(atob(key), (char) => char.charCodeAt(0));
  const hmac = await crypto.subtle.importKey("raw", raw, { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const step = Math.floor(nowMs / 1000 / otpStepSeconds);
  const hash = new DataView(await crypto.subtle.sign("HMAC", hmac, new TextEncoder().encode(`otp:${step}`)));
  // لا يبدأ بصفر، كما في الخادم.
  return String(100_000 + (hash.getUint32(0) % 900_000));
}

/** اتصال فعلي بموقعنا، لا مجرد Wi-Fi: ثلاث ثوانٍ على الأكثر. */
export async function siteReachable(): Promise<boolean> {
  if (navigator.onLine === false) return false;
  try {
    const response = await fetch("/health", { cache: "no-store", signal: AbortSignal.timeout(3000) });
    return response.ok;
  } catch {
    return false;
  }
}
