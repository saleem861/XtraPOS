import { pendingWrites } from "../components/waitingActivity";
import { hasTypedWork } from "./refreshPage";

/**
 * التحديث التلقائي (طلب المالك 29 ديسمبر 2026): الخادم يخبر الجهاز بالإصدار الجديد على اتصال واحد مفتوح
 * (liveUpdates.ts)، بلا مؤقتات تسأل. تنتقل النافذة إلى النسخة الجديدة وحدها حين تكون ساكنة على شاشة آمنة،
 * وعلى حاسوب الفرع لا يوقف برنامج التحديث الخدمة إلا والنوافذ كلها ساكنة (docs/app-update.md).
 */

/** بلا لمس ولا كتابة هذه المدة: لا أحد يعمل على الشاشة. */
export const IDLE_MS = 2 * 60_000;
/** نسخة لم تفتح بعد محاولة (شبكة ضعيفة تقدّم المحفوظ) لا تُعاد محاولتها قبل هذه المدة. */
const RETRY_MS = 30 * 60_000;
const ATTEMPT_KEY = "vellpos-auto-update";

const OVERLAYS = "[role='dialog'], [role='alertdialog'], [aria-modal='true'], dialog[open], .pos-overlay, .pos-drawer";

/** الشاشة الآمنة الظاهرة: login أو home أو pos (بلا فاتورة). null: عمل مفتوح أو نافذة فوق الشاشة. */
export function idleScreen(): string | null {
  const screen = document.querySelector<HTMLElement>("[data-idle-screen]")?.dataset.idleScreen;
  return screen && !document.querySelector(OVERLAYS) ? screen : null;
}

export function isIdle(lastActivity: number, now = Date.now()): boolean {
  if (now - lastActivity < IDLE_MS || pendingWrites() > 0) return false;
  const screen = idleScreen();
  // رقم موظف كُتب في شاشة الدخول وتُرك ليس عملاً يضيع.
  return screen !== null && (screen === "login" || !hasTypedWork());
}

/** ملفات النسخة المذكورة في صفحة البرنامج. أسماؤها تتغير مع كل إصدار. */
function pageFiles(html: string): string[] {
  return [...new Set(html.match(/\/assets\/[^"'\s<>)]+/g) ?? [])];
}

function openFiles(): Set<string> {
  return new Set([...document.querySelectorAll<HTMLElement>("script[src], link[href]")]
    .map((element) => new URL(element.getAttribute("src") ?? element.getAttribute("href") ?? "", window.location.href).pathname));
}

/** معرّف النسخة المنشورة إن كانت غير المفتوحة، أو null. لا يرمي خطأ: بلا شبكة لا يوجد جديد. */
export async function newVersion(): Promise<string | null> {
  try {
    const response = await fetch("/", { cache: "no-store" });
    if (!response.ok) return null;
    const html = await response.text();
    const files = pageFiles(html);
    if (!html.includes('id="root"') || files.length === 0) return null;
    const open = openFiles();
    return files.every((file) => open.has(file)) ? null : files.join(" ");
  } catch {
    return null;
  }
}

export function triedRecently(version: string, now = Date.now()): boolean {
  try {
    const saved = JSON.parse(sessionStorage.getItem(ATTEMPT_KEY) ?? "null") as { version?: string; at?: number } | null;
    return saved?.version === version && now - (saved.at ?? 0) < RETRY_MS;
  } catch {
    return false;
  }
}

/** false: لا تخزين، فلا تحديث تلقائي (كان سيتكرر بلا نهاية إن لم تفتح النسخة الجديدة). */
export function rememberAttempt(version: string, now = Date.now()): boolean {
  try {
    sessionStorage.setItem(ATTEMPT_KEY, JSON.stringify({ version, at: now }));
    return true;
  } catch {
    return false;
  }
}
