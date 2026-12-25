/**
 * تطبيق أندرويد «VELLPOS» (طلب المالك 22 ديسمبر 2026): غلاف يفتح هذا الموقع في متصفح الهاتف نفسه (Trusted Web Activity)،
 * فتعمل البصمة والكاميرا والعمل بلا اتصال كما هي، وتصله تعديلاتنا من الموقع مباشرة. مشروعه في android/.
 * تطبيق واحد للزبون وللموظف، لكل الشركات (المالك 25 ديسمبر 2026): يفتح على عضوية الزبون (رسالة واتساب، أو رمز OTP بلا إنترنت)،
 * و«دخول الموظفين» زر صغير تحتها. الموظف يمسح QR «إضافة موبايل جديد»، أو يكتب رقم موبايله ويرسل رسالة واتساب (‎/?staff=1‎)، فيُربط الهاتف بشركته وفرعه.
 */
import { staffEntryPending } from "../api/staffEntry";
import { phoneIsSaleDevice } from "./customerApp";

export const androidPackage = "com.vellpos.app";

const sessionKey = "vellpos-android-app";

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

/** ما يفتحه «/» داخل التطبيق: برنامج المحل لهاتف مربوط (أو رابط ربط)، وإلا عضوية الزبون وفيها «دخول الموظفين». */
export function androidStart(pathname: string): "app" | "member" | null {
  if (pathname !== "/" || !inAndroidApp()) return null;
  const query = params();
  return phoneIsSaleDevice() || staffEntryPending() !== null || ["link", "join", "app-install", "setup", "staff"].some((name) => query.has(name)) ? "app" : "member";
}

/** QR «إضافة موبايل جديد» الذي مسحه التطبيق. يؤخذ الرمز وحده، فيبقى التنقل داخل موقعنا. */
export function androidLinkTarget(text: string): string | null {
  let url: URL;
  try {
    url = new URL(text.trim());
  } catch {
    return null;
  }
  const link = url.searchParams.get("link") ?? "";
  return url.pathname === "/" && /^XQ-[A-Za-z0-9_-]{16,64}$/.test(link) ? `/?link=${encodeURIComponent(link)}` : null;
}
