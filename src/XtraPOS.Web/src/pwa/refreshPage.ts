import { SCREEN_PARAM, screenCardFrom } from "../components/OpenInNewWindow";
import { pendingWrites, subscribeWaiting } from "../components/waitingActivity";
import { PURCHASE_BACKUP_KEY, TRANSFER_BACKUP_KEY } from "../inventory/draftAutosave";
import { isOnline } from "../offline/connection";

/**
 * زر «تحديث» في هيدر الموبايل (طلب المالك 23 ديسمبر 2026): يعيد تحميل الصفحة بنقرة واحدة، فتأتي معها النسخة الجديدة
 * إن نُشرت، ويرجع إلى الشاشة المفتوحة نفسها. السلة والجرد المحفوظ والعمليات دون اتصال محفوظة على الجهاز أصلاً،
 * وما كُتب ولم يُحفظ يُسأل عنه أولاً.
 */

/** شاشة تعرف ما لم يُحفظ فيها (الجرد): تعالجه بنفسها بـ preventDefault، أو تعلن checked فلا تُفحص الحقول. */
export const BEFORE_REFRESH = "xtrapos-before-refresh";
export interface BeforeRefreshDetail {
  checked: boolean;
}

const WRITE_WAIT_MS = 10_000;

/** بطاقات الشاشات التي فُتحت منذ الرئيسية، من الخارج إلى الداخل. */
let opened: { card: string; screen: string }[] = [];
const typed = new Set<HTMLInputElement | HTMLTextAreaElement>();

function present(card: string) {
  return document.querySelector(`[data-screen="${CSS.escape(card)}"]`) !== null;
}

/** بطاقة ظاهرة الآن تعني أن شاشتها أُغلقت بـ«رجوع». */
function dropClosed() {
  while (opened.length > 0 && present(opened[opened.length - 1].card)) opened.pop();
}

function onClick(event: MouseEvent) {
  const found = screenCardFrom(event.target);
  if (!found) return;
  dropClosed();
  // نوافذ شاشة البيع (الجرار، المحفوظات…) لا تُفتح وحدها بعد التحديث: يكفي الرجوع إلى شاشة البيع.
  const card = /^(pos|drawer)\./.test(found.id) ? "home.pos" : found.id;
  if (opened.some((entry) => entry.card === card)) return;
  opened.push({ card, screen: card === "home.attendance" ? "home.attendanceLog" : card });
}

/** حقول البحث والفلاتر ليست عملاً يضيع. */
function isFilter(field: HTMLInputElement | HTMLTextAreaElement) {
  if (field instanceof HTMLInputElement && ["search", "checkbox", "radio", "date", "month", "file"].includes(field.type)) return true;
  if (/بحث|ابحث/.test(`${field.placeholder} ${field.getAttribute("aria-label") ?? ""}`)) return true;
  return field.closest('[class*="filter"], [class*="search"], [role="search"]') !== null;
}

function onInput(event: Event) {
  const field = event.target;
  if ((field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement) && !isFilter(field)) typed.add(field);
}

function onHome() {
  opened = [];
}

/** يُركَّب مرة مع التطبيق، ويعيد دالة الإزالة. */
export function installRefreshTracking(): () => void {
  document.addEventListener("click", onClick, true);
  document.addEventListener("input", onInput, true);
  window.addEventListener("xtrapos-home", onHome);
  return () => {
    document.removeEventListener("click", onClick, true);
    document.removeEventListener("input", onInput, true);
    window.removeEventListener("xtrapos-home", onHome);
    opened = [];
    typed.clear();
  };
}

/** حقل كُتب فيه وما زال ظاهراً وفيه قيمة. */
export function hasTypedWork(): boolean {
  for (const field of typed) if (!field.isConnected) typed.delete(field);
  return [...typed].some((field) => field.value.trim() !== "");
}

/** الشاشة التي تُفتح بعد التحديث، أو null للرئيسية. */
export function screenToReopen(): string | null {
  dropClosed();
  const screen = opened.at(-1)?.screen ?? null;
  // فاتورة أو تحويل لم يكتمل حفظه: شاشة القائمة فيها «استعادة». و«جديد» لا يفتح مستنداً فارغاً مكانه.
  for (const [group, key] of [["purchases", PURCHASE_BACKUP_KEY], ["transfers", TRANSFER_BACKUP_KEY]]) {
    if (screen === `${group}.new` || (screen?.startsWith(`${group}.`) && localStorage.getItem(key) !== null)) return `home.${group}`;
  }
  return screen;
}

/** تنتهي حين لا يبقى حفظ جارٍ. false: ما زال جارياً بعد المهلة. */
export function writesSettled(limit = WRITE_WAIT_MS): Promise<boolean> {
  if (pendingWrites() === 0) return Promise.resolve(true);
  return new Promise((resolve) => {
    const finish = (settled: boolean) => {
      window.clearTimeout(timer);
      stop();
      resolve(settled);
    };
    const timer = window.setTimeout(() => finish(false), limit);
    const stop = subscribeWaiting(() => { if (pendingWrites() === 0) finish(true); });
  });
}

/** دون اتصال تُفتح الصفحة من المحفوظ على الجهاز؛ إن لم تُحفظ بعد فالتحديث يعرض صفحة خطأ المتصفح. */
export async function canReloadNow(): Promise<boolean> {
  if (isOnline()) return true;
  try {
    return Boolean(await (await caches.open("vellpos-app-v1")).match("/__app-shell"));
  } catch {
    return false;
  }
}

export const refreshNavigation = { reload: () => window.location.reload() };

export function reloadPage(show?: string) {
  const url = new URL(window.location.href);
  const screen = show ?? screenToReopen();
  if (screen) url.searchParams.set(SCREEN_PARAM, screen);
  else url.searchParams.delete(SCREEN_PARAM);
  window.history.replaceState(window.history.state, "", url.pathname + url.search + url.hash);
  refreshNavigation.reload();
}
