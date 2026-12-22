/**
 * هاتف زبون: فتح بطاقة عضويته فيه (لا جهاز بيع). أيقونة قديمة مثبتة على الشاشة الرئيسية تبدأ من «/»
 * (ملف تثبيت VellPOS)، فتُحوَّل إلى البطاقة بدل شاشة إعداد الجهاز.
 */
export const customerAppKey = "vellpos-customer-app";

function read(key: string) {
  try {
    return localStorage.getItem(key);
  } catch {
    return null;
  }
}

/** الهاتف مربوط كجهاز بيع (تابع للمركز أو جهاز فرع). */
export function phoneIsSaleDevice() {
  return Boolean(read("xtrapos.centralHost.device") || read("xtrapos.deviceMarker"));
}

export function markCustomerPhone() {
  if (phoneIsSaleDevice()) return;
  try {
    localStorage.setItem(customerAppKey, "1");
  } catch {
    // بلا تخزين: يبقى زر «أنا زبون» في شاشة الإعداد.
  }
}

function installed() {
  return window.matchMedia?.("(display-mode: standalone)").matches === true || (navigator as { standalone?: boolean }).standalone === true;
}

/** «/» على أيقونة مثبتة في هاتف زبون: تفتح بطاقة العضوية. ‎/?setup=1 يُظهر الإعداد رغم ذلك. */
export function opensCustomerCard(pathname: string, search: string) {
  const query = new URLSearchParams(search);
  if (pathname !== "/" || query.get("setup") === "1") return false;
  // رابط ربط جهاز موظف: يُكمل الربط ولو كانت في الهاتف بطاقة عضوية.
  if (query.has("link") || query.has("join") || query.has("app-install")) return false;
  return installed() && read(customerAppKey) === "1" && !phoneIsSaleDevice();
}
