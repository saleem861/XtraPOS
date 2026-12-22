/**
 * تطبيق أندرويد «VELLPOS» (طلب المالك 22 ديسمبر 2026): غلاف يفتح هذا الموقع في متصفح الهاتف نفسه (Trusted Web Activity)،
 * فتعمل البصمة والكاميرا والعمل بلا اتصال كما هي، وتصله تعديلاتنا من الموقع مباشرة. مشروعه في android/.
 * الزبون يرى بطاقة العضوية فقط. الموظف يمسح QR «إضافة موبايل جديد» مرة واحدة فيُربط الهاتف بشركته وفرعه.
 */
import { phoneIsSaleDevice } from "./customerApp";
import { readCardPasswordId, readOfflineCard } from "./offlineCard";

export const androidPackage = "com.vellpos.app";
/** شاشة مسح رمز المحل ولو كانت في الهاتف بطاقة. */
export const androidScanPath = "/?apk=1&scan=1";
/** «دخول الموظفين»: مسح QR ربط الموبايل بالشركة، ثم الدخول برقم الموظف. */
export const androidStaffPath = "/?apk=1&staff=1";

const sessionKey = "vellpos-android-app";
const walletTicketKey = "vellpos-wallet-card";

function params() {
  return new URLSearchParams(window.location.search);
}

/** الصفحة مفتوحة داخل التطبيق: من عنوان البداية (‎?apk=‎) أو من رابط فتحه أندرويد فيه. يبقى ذلك بعد التنقل. */
export function inAndroidApp() {
  const here = params().has("apk") || document.referrer.startsWith(`android-app://${androidPackage}`);
  try {
    if (here) sessionStorage.setItem(sessionKey, "1");
    return here || sessionStorage.getItem(sessionKey) === "1";
  } catch {
    return here;
  }
}

function hasCard() {
  try {
    return Boolean(localStorage.getItem(walletTicketKey) || readCardPasswordId() || readOfflineCard());
  } catch {
    return false;
  }
}

export type AndroidStart = "app" | "start" | "staff" | "card";

/** ما يفتحه «/» داخل التطبيق: برنامج المحل لهاتف مربوط (أو رابط ربط)، وبطاقة الزبون، أو شاشة المسح. */
export function androidStart(pathname: string): AndroidStart | null {
  if (pathname !== "/" || !inAndroidApp()) return null;
  const query = params();
  if (phoneIsSaleDevice() || ["link", "join", "app-install", "setup"].some((name) => query.has(name))) return "app";
  if (query.get("staff") === "1") return "staff";
  return hasCard() && query.get("scan") !== "1" ? "card" : "start";
}

/** رمز مسحه التطبيق: رمز شاشة المحل (عضوية)، أو QR ربط موبايل موظف. المسار فقط يؤخذ، فيبقى التنقل داخل موقعنا. */
export function androidScanTarget(text: string): string | null {
  let url: URL;
  try {
    url = new URL(text.trim());
  } catch {
    return null;
  }
  const link = url.searchParams.get("link") ?? "";
  if (url.pathname === "/" && /^XQ-[A-Za-z0-9_-]{16,64}$/.test(link)) return `/?link=${encodeURIComponent(link)}`;
  const card = /^\/membership\/(card|counter|enroll)\/([A-Za-z0-9_-]{8,128})\/?$/.exec(url.pathname);
  if (!card) return null;
  const stamp = url.searchParams.get("s");
  return `/membership/${card[1]}/${card[2]}${stamp ? `?s=${encodeURIComponent(stamp)}` : ""}`;
}
