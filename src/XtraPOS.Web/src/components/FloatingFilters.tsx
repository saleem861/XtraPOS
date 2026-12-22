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

interface FloatingFiltersProps {
  /** أصناف الحاوية على الحاسوب والتابلت فقط. */
  className: string;
  /** الفلتر الرئيسي أو الفلتران الرئيسيان: ظاهران دائماً أعلى شاشة الموبايل. */
  main: ReactNode;
  /** فلاتر تسبق الرئيسي على الحاسوب (التاريخ عادة)، وهي أول الستارة على الموبايل. */
  lead?: ReactNode;
  children?: ReactNode;
  /** فلتر مفعّل غير الافتراضي: نقطة على المقبض. */
  active: boolean;
  /** ما هو معروض الآن بكلمات قليلة («اليوم · كل الفروع»)، يظهر على المقبض. */
  summary?: string;
  /** نص يصف الفلاتر الحالية: عند تغيّره تعود القائمة إلى أولها. */
  resetKey: string;
  onSubmit?: () => void;
}

/**
 * فلاتر شاشات الاستعراض والتقارير. على الحاسوب حقول عادية متجاورة بترتيبها (lead ثم main ثم children).
 * على الموبايل: الفلتر الرئيسي وتحته مقبض «فلاتر» يُنقر أو يُسحب للأسفل فتنزل باقي الفلاتر كستارة
 * فوق النتائج، ويُسحب للأعلى فتُطوى. والشريط كله يمر مع النتائج: يختفي عند سحبها للأعلى ويعود
 * عائماً مطوياً عند سحبها للأسفل (طلب المالك 22 ديسمبر 2026).
 */
export function FloatingFilters(props: FloatingFiltersProps) {
  if (isPhoneUi()) return <PhoneFilters {...props} />;
  return (
    <form className={props.className} onSubmit={(event) => { event.preventDefault(); props.onSubmit?.(); }}>
      {props.lead}
      {props.main}
      {props.children}
    </form>
  );
}

/** أقرب عنصر يُمرَّر عمودياً، وهو نفسه الذي يلتصق به الشريط؛ وإلا فالصفحة. */
function scrollerOf(element: HTMLElement): HTMLElement {
  for (let parent = element.parentElement; parent && parent !== document.body; parent = parent.parentElement) {
    if (/auto|scroll/.test(getComputedStyle(parent).overflowY)) return parent;
  }
  return (document.scrollingElement as HTMLElement | null) ?? document.documentElement;
}

/** بُعد الشريط الملتصق عن أعلى المُمرَّر (الشريط العلوي حين تُمرَّر الصفحة كلها). */
function stickyTop(bar: HTMLElement): number {
  return Number.parseFloat(getComputedStyle(bar).top) || 0;
}

function PhoneFilters({ main, lead, children, active, summary, resetKey, onSubmit }: FloatingFiltersProps) {
  const [open, setOpen] = useState(false);
  // أثناء السحب فقط: نسبة الستارة المكشوفة (0 مطوية، 1 مفتوحة).
  const [dragged, setDragged] = useState<number | null>(null);
  const [fullHeight, setFullHeight] = useState(0);
  const form = useRef<HTMLFormElement>(null);
  const fields = useRef<HTMLDivElement>(null);
  const showBar = useRef<() => void>(() => undefined);
  const raiseBar = useRef<() => void>(() => undefined);
  const openNow = useRef(false);
  const drag = useRef<{ y: number; open: boolean; moved: boolean; lastY: number; lastTime: number; speed: number } | null>(null);
  const swallowClick = useRef(false);

  const lowered = open || dragged !== null;
  useEffect(() => {
    openNow.current = lowered;
    if (lowered) showBar.current();
  }, [lowered]);

  useEffect(() => {
    if (!open) return;
    // بعد أن يستقر الشريط في مكانه (انتقال 200 مللي ثانية) حتى يُقاس بُعده الصحيح.
    const timer = window.setTimeout(() => raiseBar.current(), 220);
    return () => window.clearTimeout(timer);
  }, [open]);

  // ارتفاع الستارة من محتواها: يتبع خانة تظهر وهي مفتوحة (رقم الشيك) أو دوران الهاتف.
  useEffect(() => {
    const bar = form.current;
    const content = fields.current;
    if (!bar || !content || typeof ResizeObserver === "undefined") return;
    const list = scrollerOf(bar);
    const observer = new ResizeObserver(() => {
      // لا تتجاوز أسفل الشاشة (الوضع الأفقي ولوحة المفاتيح): يبقى المقبض ظاهراً وتُمرَّر الخانات داخلها.
      content.style.maxHeight = `${Math.max(90, list.clientHeight - stickyTop(bar) - bar.offsetHeight - 6)}px`;
      setFullHeight(content.offsetHeight);
    });
    observer.observe(content);
    observer.observe(list);
    return () => observer.disconnect();
  }, []);

  useEffect(() => {
    const bar = form.current;
    if (!bar) return;
    const list = scrollerOf(bar);
    const page = list === document.scrollingElement || list === document.documentElement;
    const events: HTMLElement | Document = page ? document : list;
    // الصفحة نفسها تُمرَّر: الشريط يلتصق تحت الشريط العلوي لا خلفه.
    bar.toggleAttribute("data-page", page);
    // ما يُمرَّر قبل أن يلتصق الشريط (بطاقة فوقه أو هامش): حتى ذلك الحد يمر طبيعياً مع الصفحة.
    let start = 0;
    const measure = () => {
      if (list.scrollTop > 0 || offset > 0) return;
      start = Math.max(0, bar.getBoundingClientRect().top - (page ? 0 : list.getBoundingClientRect().top) - stickyTop(bar));
    };
    let offset = 0;
    let last = 0;
    let touching = false;
    let touchedList = false;
    let timer = 0;

    const position = () => Math.max(0, Math.min(list.scrollTop, list.scrollHeight - list.clientHeight) - start);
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
    measure();
    last = position();
    const onPointerDown = (event: Event) => { touchedList = !bar.contains(event.target as Node); };
    const onTouchStart = () => { touching = true; measure(); };
    const onTouchEnd = () => { touching = false; settleSoon(); };
    showBar.current = () => { touchedList = false; if (offset > 0) place(0, true); };
    // شيء فوق الشريط (بطاقة الزبون): يصعد الشريط إلى أعلى الشاشة قبل نزول الستارة حتى تتسع لها.
    raiseBar.current = () => {
      const above = bar.getBoundingClientRect().top - (page ? 0 : list.getBoundingClientRect().top) - stickyTop(bar);
      if (offset === 0 && above > 1) list.scrollBy?.({ top: above, behavior: "smooth" });
    };
    const onFocus = () => showBar.current();

    events.addEventListener("scroll", onScroll, { passive: true });
    events.addEventListener("pointerdown", onPointerDown);
    events.addEventListener("touchstart", onTouchStart, { passive: true });
    events.addEventListener("touchend", onTouchEnd);
    events.addEventListener("touchcancel", onTouchEnd);
    bar.addEventListener("focusin", onFocus);
    return () => {
      window.clearTimeout(timer);
      events.removeEventListener("scroll", onScroll);
      events.removeEventListener("pointerdown", onPointerDown);
      events.removeEventListener("touchstart", onTouchStart);
      events.removeEventListener("touchend", onTouchEnd);
      events.removeEventListener("touchcancel", onTouchEnd);
      bar.removeEventListener("focusin", onFocus);
    };
  }, []);

  const shownKey = useRef(resetKey);
  useEffect(() => {
    if (shownKey.current === resetKey) return;
    shownKey.current = resetKey;
    if (form.current) scrollerOf(form.current).scrollTop = 0;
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

  const className = ["floating-filters", open ? "is-open" : "", dragged !== null ? "is-dragging" : ""].filter(Boolean).join(" ");
  return (
    <form ref={form} className={className} onSubmit={(event) => { event.preventDefault(); setOpen(false); onSubmit?.(); }}>
      <div className="floating-filters-main">{main}</div>
      <div className="floating-filters-slot">
        <div className="floating-filters-curtain">
          <div className="floating-filters-panel" style={{ height: (dragged ?? (open ? 1 : 0)) * fullHeight }}>
            <div className="floating-filters-fields" ref={fields}>{lead}{children}</div>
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
              {summary ? <small className="floating-filters-summary">{summary}</small> : null}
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
