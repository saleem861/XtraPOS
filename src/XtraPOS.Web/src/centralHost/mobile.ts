/** الملاحظة 21: النظام يتعرف على Android أو iOS، فيبدأ إعداد الجهاز بمسار «جهاز تابع». */
export type MobilePlatform = "android" | "ios" | null;

export function mobilePlatform(
  userAgent: string = typeof navigator === "undefined" ? "" : navigator.userAgent,
  platform: string = typeof navigator === "undefined" ? "" : navigator.platform,
  touchPoints: number = typeof navigator === "undefined" ? 0 : navigator.maxTouchPoints ?? 0,
): MobilePlatform {
  if (/android/i.test(userAgent)) return "android";
  if (/iphone|ipad|ipod/i.test(userAgent)) return "ios";
  // iPadOS يعرّف نفسه كـ Mac، ويُعرف بشاشة اللمس.
  if (platform === "MacIntel" && touchPoints > 1) return "ios";
  return null;
}

/** أقصر ضلع للشاشة (بكسل CSS) من عنده فما فوق تظهر الشاشات الكاملة كالحاسوب. */
export const FULL_SCREEN_MIN_SIDE = 700;

/** هاتف فقط: Android/iOS بشاشة صغيرة. التابليت والايباد الكبير يأخذان الواجهة الكاملة كويندوز ولينوكس. */
export function isMobileDevice(
  platform: MobilePlatform = mobilePlatform(),
  shortSide: number = typeof window === "undefined" ? 0 : Math.min(window.screen?.width || window.innerWidth, window.screen?.height || window.innerHeight),
): boolean {
  return platform !== null && shortSide < FULL_SCREEN_MIN_SIDE;
}

let phoneUi: boolean | null = null;

/**
 * واجهة الموبايل (تُحسب مرة عند فتح التطبيق): الشاشات بتصميم الهاتف، بلا لوحات مفاتيح الشاشة
 * (للهاتف لوحته). تضع الصنف is-phone على ‎<html>‎ فتعمل قواعد CSS حتى في الوضع الأفقي.
 */
export function isPhoneUi(): boolean {
  if (phoneUi === null) phoneUi = isMobileDevice();
  return phoneUi;
}

export function markPhoneUi(root: HTMLElement = document.documentElement): void {
  root.classList.toggle("is-phone", isPhoneUi());
}

/** للاختبار. */
export function resetPhoneUi(value: boolean | null = null): void {
  phoneUi = value;
}

/** عنوان أدخله المستخدم ← أصل https بلا مسار. http يُقبل فقط لعناوين الشبكة المحلية (خدمة الفرع). */
export function normalizeAddress(value: string, allowLocalHttp = false): string | null {
  let text = value.trim();
  if (!text) return null;
  if (!/^[a-z]+:\/\//i.test(text)) text = `https://${text}`;
  let url: URL;
  try {
    url = new URL(text);
  } catch {
    return null;
  }
  if (url.protocol !== "https:" && url.protocol !== "http:") return null;
  if (url.protocol === "http:" && !allowLocalHttp && url.hostname !== "localhost" && url.hostname !== "127.0.0.1") return null;
  if ((url.pathname && url.pathname !== "/") || url.search || url.hash || url.username) return null;
  return url.origin.toLowerCase();
}
