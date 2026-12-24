/** «تفعيل النظام» من بوابة الاشتراك: الرمز ينتقل إلى معالج الإعداد في التبويب نفسه، ويُقرأ مرة واحدة. */
const storageKey = "vellpos.activation-code";

export function isLicensedSite(): boolean {
  return window.location.hostname === "app.vellpos.com" || window.location.hostname === "app.xtrapos.uk";
}

export function rememberActivationCode(code: string) {
  sessionStorage.setItem(storageKey, code);
}

export function takeActivationCode(): string | null {
  const code = sessionStorage.getItem(storageKey);
  sessionStorage.removeItem(storageKey);
  return code;
}
