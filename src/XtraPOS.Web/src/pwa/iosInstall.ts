import type { DeviceSession } from "../types/setup";
import { redeemInstallTicket, requestInstallTicket } from "../api/centralHost";

/**
 * iPhone: الأيقونة المثبتة من Safari على الشاشة الرئيسية لها تخزين منفصل عن Safari، فكانت تفتح شاشة الإعداد
 * رغم أن الهاتف رُبط في Safari. الهاتف المربوط في Safari يُعاد تحميله مرة على ‎/?app-install=رمز‎، فيقرأ Safari
 * ملف تثبيت يبدأ من ‎/?install=رمز‎ (index.html)، والأيقونة تأخذ الربط بهذا الرمز عند أول فتح.
 */
const preparedKey = "xtrapos.appInstallPrepared";
const codePattern = /^XI-[A-Za-z0-9_-]{32}$/;

export function isApplePhone(agent: string = navigator.userAgent, touchPoints: number = navigator.maxTouchPoints ?? 0): boolean {
  return /iPhone|iPad|iPod/i.test(agent) || (agent.includes("Macintosh") && touchPoints > 1);
}

export function isInstalledApp(): boolean {
  return window.matchMedia?.("(display-mode: standalone)").matches === true || (navigator as { standalone?: boolean }).standalone === true;
}

function param(name: string, search: string): string {
  const value = new URLSearchParams(search).get(name) ?? "";
  return codePattern.test(value) ? value : "";
}

/** فتح الأيقونة: إن لم يكن الهاتف مربوطاً في تخزينها، يأخذ الربط من رمز التثبيت. يزيل الرمز من العنوان دائماً. */
export async function takeInstalledLink(hasDevice: boolean, save: (session: DeviceSession) => void): Promise<boolean> {
  const code = param("install", window.location.search);
  if (!code) return false;
  try {
    const url = new URL(window.location.href);
    url.searchParams.delete("install");
    window.history.replaceState(window.history.state, "", url.pathname + url.search + url.hash);
  } catch {
    // لا شيء.
  }
  if (hasDevice) return false;
  const link = await redeemInstallTicket(code);
  if (!link) return false;
  save({ deviceId: link.deviceId, deviceToken: link.deviceToken } as DeviceSession);
  return true;
}

/** هاتف iPhone مربوط في Safari (لا الأيقونة): يجهّز ملف التثبيت برمز الربط، مرة لكل تبويب. */
export async function prepareAppleInstall(session: DeviceSession): Promise<void> {
  if (!isApplePhone() || isInstalledApp()) return;
  if (param("app-install", window.location.search)) return;
  try {
    if (sessionStorage.getItem(preparedKey) === "1") return;
    sessionStorage.setItem(preparedKey, "1");
  } catch {
    return;
  }
  try {
    const code = await requestInstallTicket(session);
    if (codePattern.test(code)) window.location.replace(`/?app-install=${encodeURIComponent(code)}`);
  } catch {
    // بلا رمز: الأيقونة تحتاج ربطاً من داخلها كما كان.
  }
}
