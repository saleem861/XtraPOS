import { useEffect, useLayoutEffect, useRef, useState } from "react";
import { createPortal } from "react-dom";
import { ExternalLink } from "lucide-react";

/**
 * «فتح بنافذة جديدة» (طلب المالك 19 ديسمبر 2026): النقر بالزر الأيمن (أو الضغط المطوّل على الموبايل)
 * على أي بطاقة تفتح شاشة يعرض هذا الخيار، فتُفتح الشاشة نفسها في نافذة مستقلة والنافذة الحالية تبقى كما هي.
 * البطاقة تحمل `data-screen` بمعرّف الاختصار نفسه (home.pos، audit.sales …)، والنافذة الجديدة تفتح
 * التطبيق بـ`?screen=<المعرّف>` فتفتحه الرئيسية مباشرة بعد الدخول وبنفس الصلاحيات.
 */
export const SCREEN_PARAM = "screen";

export function screenUrl(id: string, location: Pick<Location, "origin" | "pathname"> = window.location): string {
  return `${location.origin}${location.pathname}?${SCREEN_PARAM}=${encodeURIComponent(id)}`;
}

/** يفتح الشاشة في نافذة جديدة بحجم النافذة الحالية. يعيد false إذا منع المتصفح النوافذ المنبثقة. */
export function openScreenInNewWindow(id: string): boolean {
  const width = Math.max(360, Math.round(window.outerWidth || window.innerWidth || 1200));
  const height = Math.max(480, Math.round(window.outerHeight || window.innerHeight || 800));
  const left = Math.round((window.screenX || 0) + 32);
  const top = Math.round((window.screenY || 0) + 32);
  const opened = window.open(screenUrl(id), "_blank", `popup=yes,width=${width},height=${height},left=${left},top=${top}`);
  if (opened) {
    try { opened.opener = null; } catch { /* نافذة من نفس الموقع؛ لا حاجة للربط بها */ }
  }
  return Boolean(opened);
}

/** معرّف الشاشة المطلوبة في هذه النافذة (مرة واحدة): يُقرأ ويُحذف من العنوان حتى لا يتكرر عند التحديث. */
export function takeRequestedScreen(): string | null {
  try {
    const url = new URL(window.location.href);
    const id = url.searchParams.get(SCREEN_PARAM);
    if (!id) return null;
    url.searchParams.delete(SCREEN_PARAM);
    window.history.replaceState(window.history.state, "", url.pathname + url.search + url.hash);
    return id;
  } catch {
    return null;
  }
}

/** البطاقة التي تحت المؤشر إن كانت تفتح شاشة (ومفعّلة). */
export function screenCardFrom(target: EventTarget | null): { id: string; title: string } | null {
  if (!(target instanceof Element)) return null;
  const card = target.closest<HTMLElement>("[data-screen]");
  if (!card) return null;
  if (card instanceof HTMLButtonElement && card.disabled) return null;
  const id = card.dataset.screen?.trim();
  if (!id) return null;
  const title = card.querySelector("strong")?.textContent?.trim() || card.textContent?.trim() || "";
  return { id, title };
}

interface MenuState {
  id: string;
  title: string;
  x: number;
  y: number;
}

/** قائمة الزر الأيمن: تُركَّب مرة واحدة للتطبيق وتعمل على كل بطاقة تحمل `data-screen`. */
export function NewWindowMenu() {
  const [menu, setMenu] = useState<MenuState | null>(null);
  const [blocked, setBlocked] = useState(false);
  const [position, setPosition] = useState<{ left: number; top: number } | null>(null);
  const ref = useRef<HTMLDivElement>(null);

  useEffect(() => {
    function onContextMenu(event: MouseEvent) {
      const card = screenCardFrom(event.target);
      if (!card) return;
      event.preventDefault();
      setBlocked(false);
      setPosition(null);
      setMenu({ ...card, x: event.clientX, y: event.clientY });
    }
    document.addEventListener("contextmenu", onContextMenu);
    return () => document.removeEventListener("contextmenu", onContextMenu);
  }, []);

  useEffect(() => {
    if (!menu) return;
    const close = () => setMenu(null);
    function onPointerDown(event: PointerEvent) {
      if (ref.current && event.target instanceof Node && ref.current.contains(event.target)) return;
      close();
    }
    function onKey(event: KeyboardEvent) {
      if (event.key === "Escape") close();
    }
    document.addEventListener("pointerdown", onPointerDown, true);
    document.addEventListener("keydown", onKey);
    window.addEventListener("resize", close);
    window.addEventListener("scroll", close, true);
    window.addEventListener("blur", close);
    return () => {
      document.removeEventListener("pointerdown", onPointerDown, true);
      document.removeEventListener("keydown", onKey);
      window.removeEventListener("resize", close);
      window.removeEventListener("scroll", close, true);
      window.removeEventListener("blur", close);
    };
  }, [menu]);

  // القائمة تبقى داخل الشاشة كلها (الموبايل العمودي والشاشات العريضة).
  useLayoutEffect(() => {
    if (!menu || !ref.current) return;
    const rect = ref.current.getBoundingClientRect();
    const margin = 8;
    const maxLeft = Math.max(margin, window.innerWidth - rect.width - margin);
    const maxTop = Math.max(margin, window.innerHeight - rect.height - margin);
    // RTL: القائمة تمتد يسار المؤشر.
    const left = Math.min(maxLeft, Math.max(margin, menu.x - rect.width));
    const top = Math.min(maxTop, Math.max(margin, menu.y));
    setPosition({ left, top });
    ref.current.querySelector<HTMLButtonElement>("button")?.focus();
  }, [menu, blocked]);

  if (!menu) return null;
  return createPortal(
    <div
      ref={ref}
      className="new-window-menu"
      role="menu"
      dir="rtl"
      aria-label={menu.title || "خيارات البطاقة"}
      style={position ? { left: position.left, top: position.top } : { left: -9999, top: -9999 }}
      onContextMenu={(event) => event.preventDefault()}
    >
      {menu.title ? <p className="new-window-menu-title">{menu.title}</p> : null}
      <button
        type="button"
        role="menuitem"
        onClick={() => {
          if (openScreenInNewWindow(menu.id)) setMenu(null);
          else setBlocked(true);
        }}
      >
        <ExternalLink aria-hidden="true" />
        <span>فتح بنافذة جديدة</span>
      </button>
      {blocked ? <p className="new-window-menu-error" role="alert">اسمح للمتصفح بفتح النوافذ المنبثقة لهذا الموقع ثم أعد المحاولة.</p> : null}
    </div>,
    document.body,
  );
}
