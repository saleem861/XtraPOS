import { ChevronDown, SlidersHorizontal } from "lucide-react";
import { useEffect, useRef, useState, type PointerEvent as ReactPointerEvent, type ReactNode } from "react";
import { isPhoneUi } from "../centralHost/mobile";
import "./floatingFilters.css";

/** أقل حركة (بكسل) تُعدّ سحباً لا نقرة. */
const DRAG_SLOP = 6;
/** سرعة (بكسل/مللي ثانية) يُكمل عندها السحب السريع الفتح أو الطي مهما كانت المسافة. */
const FLICK_SPEED = 0.4;
/** سكون التمرير الذي يستقر بعده الشريط ظاهراً أو مخفياً بدل أن يبقى نصفه. */
const SETTLE_MS = 140;

/** إزاحة الشريط بعد تمرير القائمة: ينزاح مع الإصبع، ولا يتجاوز ارتفاعه ولا مقدار التمرير نفسه. */
export function nextBarOffset(offset: number, delta: number, height: number, scrollTop: number): number {
  return Math.max(0, Math.min(offset + delta, height, scrollTop));
}

/** هل تنتهي الستارة مفتوحة بعد رفع الإصبع؟ السرعة أولاً، ثم ربع المسافة يكفي لتغيير الحالة. */
export function curtainOpens(startedOpen: boolean, fraction: number, speed: number): boolean {
  if (Math.abs(speed) > FLICK_SPEED) return speed > 0;
  return startedOpen ? fraction > 0.75 : fraction > 0.25;
}

/**
 * فلاتر شاشة قائمة. على الحاسوب حقول عادية متجاورة. على الموبايل: الفلتر الأساسي (head) وتحته مقبض
 * «فلاتر» يُنقر أو يُسحب للأسفل فتنزل باقي الفلاتر كستارة فوق النتائج، ويُسحب للأعلى فتُطوى.
 * والشريط كله يمر مع النتائج: يختفي عند سحبها للأعلى ويعود عائماً مطوياً عند سحبها للأسفل.
 * العنصر الأب هو الذي يُمرَّر.
 */
export function FloatingFilters({ head, children, active, resetKey, onSubmit }: {
  head: ReactNode;
  children: ReactNode;
  /** فلتر مفعّل: نقطة على المقبض. */
  active: boolean;
  /** عند تغيّره تعود القائمة إلى أولها. */
  resetKey: unknown;
  onSubmit: () => void;
}) {
  const [open, setOpen] = useState(false);
  // أثناء السحب فقط: نسبة الستارة المكشوفة (0 مطوية، 1 مفتوحة).
  const [dragged, setDragged] = useState<number | null>(null);
  const [fullHeight, setFullHeight] = useState(0);
  const form = useRef<HTMLFormElement>(null);
  const fields = useRef<HTMLDivElement>(null);
  const showBar = useRef<() => void>(() => undefined);
  const openNow = useRef(false);
  const drag = useRef<{ y: number; open: boolean; moved: boolean; lastY: number; lastTime: number; speed: number } | null>(null);
  const swallowClick = useRef(false);

  const lowered = open || dragged !== null;
  useEffect(() => {
    openNow.current = lowered;
    if (lowered) showBar.current();
  }, [lowered]);

  // ارتفاع الستارة من محتواها: يتبع خانة تظهر وهي مفتوحة (رقم الشيك) أو دوران الهاتف.
  useEffect(() => {
    const bar = form.current;
    const content = fields.current;
    const list = bar?.parentElement;
    if (!bar || !content || !list || !isPhoneUi() || typeof ResizeObserver === "undefined") return;
    const observer = new ResizeObserver(() => {
      // لا تتجاوز أسفل الشاشة (الوضع الأفقي ولوحة المفاتيح): يبقى المقبض ظاهراً وتُمرَّر الخانات داخلها.
      content.style.maxHeight = `${Math.max(90, list.clientHeight - bar.offsetHeight - 6)}px`;
      setFullHeight(content.offsetHeight);
    });
    observer.observe(content);
    observer.observe(list);
    return () => observer.disconnect();
  }, []);

  useEffect(() => {
    const bar = form.current;
    const list = bar?.parentElement;
    if (!bar || !list || !isPhoneUi()) return;
    let offset = 0;
    let last = list.scrollTop;
    let touching = false;
    let touchedList = false;
    let timer = 0;

    const position = () => Math.max(0, Math.min(list.scrollTop, list.scrollHeight - list.clientHeight));
    const place = (next: number, settle: boolean) => {
      offset = next;
      // سمات لا أصناف: className يكتبه React فيمحو ما أُضيف خارجه.
      bar.toggleAttribute("data-settling", settle);
      bar.toggleAttribute("data-floating", position() > offset);
      bar.style.transform = offset > 0 ? `translateY(${-offset}px)` : "";
    };
    const settleSoon = () => {
      window.clearTimeout(timer);
      timer = window.setTimeout(() => {
        const hidden = Math.min(bar.offsetHeight, position());
        if (touching || offset <= 0 || offset >= hidden) return;
        place(offset > hidden / 2 ? hidden : 0, true);
      }, SETTLE_MS);
    };
    const onScroll = () => {
      const top = position();
      const delta = top - last;
      last = top;
      if (delta === 0) return;
      const focused = bar.contains(document.activeElement);
      if (touchedList) {
        // سحب النتائج نفسها يطوي الستارة ويغلق لوحة المفاتيح.
        if (openNow.current) setOpen(false);
        if (focused) (document.activeElement as HTMLElement).blur();
      }
      const pinned = !touchedList && (openNow.current || focused);
      place(pinned ? 0 : nextBarOffset(offset, delta, bar.offsetHeight, top), false);
      settleSoon();
    };
    const onPointerDown = (event: PointerEvent) => { touchedList = !bar.contains(event.target as Node); };
    const onTouchStart = () => { touching = true; };
    const onTouchEnd = () => { touching = false; settleSoon(); };
    showBar.current = () => { touchedList = false; if (offset > 0) place(0, true); };
    const onFocus = () => showBar.current();

    list.addEventListener("scroll", onScroll, { passive: true });
    list.addEventListener("pointerdown", onPointerDown);
    list.addEventListener("touchstart", onTouchStart, { passive: true });
    list.addEventListener("touchend", onTouchEnd);
    list.addEventListener("touchcancel", onTouchEnd);
    bar.addEventListener("focusin", onFocus);
    return () => {
      window.clearTimeout(timer);
      list.removeEventListener("scroll", onScroll);
      list.removeEventListener("pointerdown", onPointerDown);
      list.removeEventListener("touchstart", onTouchStart);
      list.removeEventListener("touchend", onTouchEnd);
      list.removeEventListener("touchcancel", onTouchEnd);
      bar.removeEventListener("focusin", onFocus);
    };
  }, []);

  useEffect(() => {
    const list = form.current?.parentElement;
    if (list && isPhoneUi()) list.scrollTop = 0;
  }, [resetKey]);

  function startDrag(event: ReactPointerEvent<HTMLButtonElement>) {
    swallowClick.current = false;
    drag.current = { y: event.clientY, open, moved: false, lastY: event.clientY, lastTime: event.timeStamp, speed: 0 };
    event.currentTarget.setPointerCapture?.(event.pointerId);
  }

  function dragFraction(clientY: number): number {
    const start = drag.current!;
    const height = fields.current?.offsetHeight || 1;
    return Math.max(0, Math.min(1, (start.open ? 1 : 0) + (clientY - start.y) / height));
  }

  function moveDrag(event: ReactPointerEvent<HTMLButtonElement>) {
    const current = drag.current;
    if (!current) return;
    if (!current.moved && Math.abs(event.clientY - current.y) < DRAG_SLOP) return;
    current.moved = true;
    const elapsed = event.timeStamp - current.lastTime;
    if (elapsed > 0) current.speed = (event.clientY - current.lastY) / elapsed;
    current.lastY = event.clientY;
    current.lastTime = event.timeStamp;
    setDragged(dragFraction(event.clientY));
  }

  function endDrag(event: ReactPointerEvent<HTMLButtonElement>, cancelled = false) {
    const current = drag.current;
    if (current?.moved) {
      swallowClick.current = true;
      // إصبع توقّف قبل أن يُرفع: لا سرعة.
      const speed = event.timeStamp - current.lastTime > 80 ? 0 : current.speed;
      setOpen(cancelled ? current.open : curtainOpens(current.open, dragFraction(event.clientY), speed));
    }
    drag.current = null;
    setDragged(null);
  }

  const className = ["purchase-filters floating-filters", open ? "is-open" : "", dragged !== null ? "is-dragging" : ""].filter(Boolean).join(" ");
  return (
    <form ref={form} className={className} onSubmit={(event) => { event.preventDefault(); setOpen(false); onSubmit(); }}>
      {head}
      <div className="floating-filters-slot">
        <div className="floating-filters-curtain">
          <div className="floating-filters-panel" style={{ height: (dragged ?? (open ? 1 : 0)) * fullHeight }}>
            <div className="floating-filters-fields" ref={fields}>{children}</div>
          </div>
          <button
            type="button"
            className={active ? "floating-filters-handle is-active" : "floating-filters-handle"}
            aria-expanded={open}
            onPointerDown={startDrag}
            onPointerMove={moveDrag}
            onPointerUp={endDrag}
            onPointerCancel={(event) => endDrag(event, true)}
            onClick={() => { if (swallowClick.current) swallowClick.current = false; else setOpen((value) => !value); }}
          >
            <span className="floating-filters-label">
              <SlidersHorizontal aria-hidden="true" />فلاتر
              {active ? <span className="floating-filters-dot" aria-label="فلاتر مفعّلة" /> : null}
              <ChevronDown className="floating-filters-chevron" aria-hidden="true" />
            </span>
            <span className="floating-filters-grip" aria-hidden="true" />
          </button>
        </div>
      </div>
    </form>
  );
}
