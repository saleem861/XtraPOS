import { ChevronsLeft, ChevronsRight, LoaderCircle } from "lucide-react";
import { useRef, useState, type KeyboardEvent, type PointerEvent } from "react";

/** يُسحب من أقصى الطرف إلى أقصى الطرف الآخر؛ أقل من ذلك يعود المقبض مكانه ولا يُسجَّل شيء. */
const COMPLETE = 0.95;
const KEY_STEP = 0.25;

/**
 * سحب بدل الضغط (المالك 23 ديسمبر 2026): لمسة سريعة بالخطأ لا تسجل حضوراً ولا انصرافاً.
 * الدائرة عند الطرف الأيمن للحضور وتُسحب إلى اليسار، وعند الأيسر للانصراف وتُسحب إلى اليمين.
 */
export function AttendanceSlider({ label, direction, busy, busyLabel, onStart, onComplete }: {
  label: string;
  direction: "right" | "left";
  busy: boolean;
  busyLabel: string;
  /** بداية السحب. */
  onStart: () => void;
  onComplete: () => void;
}) {
  const track = useRef<HTMLDivElement>(null);
  const thumb = useRef<HTMLDivElement>(null);
  const drag = useRef<{ pointer: number; from: number; length: number } | null>(null);
  const [moved, setMoved] = useState(0);
  const [dragging, setDragging] = useState(false);
  const sign = direction === "right" ? 1 : -1;
  const shown = busy ? 1 : moved;
  const Arrow = direction === "right" ? ChevronsRight : ChevronsLeft;

  function finish(progress: number) {
    drag.current = null;
    setDragging(false);
    setMoved(0);
    if (progress >= COMPLETE) onComplete();
  }
  const progressAt = (event: PointerEvent) => {
    const { from, length } = drag.current!;
    return Math.min(1, Math.max(0, ((event.clientX - from) * sign) / length));
  };

  function down(event: PointerEvent<HTMLDivElement>) {
    if (busy || drag.current || event.button > 0) return;
    const length = (track.current?.getBoundingClientRect().width ?? 0) - (thumb.current?.getBoundingClientRect().width ?? 0);
    drag.current = { pointer: event.pointerId, from: event.clientX, length: Math.max(1, length) };
    event.currentTarget.setPointerCapture?.(event.pointerId);
    setDragging(true);
    onStart();
  }
  function move(event: PointerEvent) {
    if (drag.current?.pointer === event.pointerId) setMoved(progressAt(event));
  }
  function key(event: KeyboardEvent) {
    const forward = direction === "right" ? "ArrowRight" : "ArrowLeft";
    if (busy || (event.key !== "ArrowRight" && event.key !== "ArrowLeft")) return;
    event.preventDefault();
    if (moved === 0 && event.key === forward) onStart();
    const next = Math.min(1, Math.max(0, moved + (event.key === forward ? KEY_STEP : -KEY_STEP)));
    if (next >= 1) finish(1);
    else setMoved(next);
  }

  return (
    <div ref={track} className={`attendance-slider is-${direction}${dragging ? " is-dragging" : ""}${busy ? " is-busy" : ""}`} style={{ "--slide": shown } as React.CSSProperties}>
      <span className="attendance-slider-label">{busy ? busyLabel : label}</span>
      <div
        ref={thumb}
        className="attendance-slider-thumb"
        role="slider"
        tabIndex={0}
        aria-label={label}
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={Math.round(shown * 100)}
        aria-disabled={busy}
        onPointerDown={down}
        onPointerMove={move}
        onPointerUp={(event) => { if (drag.current?.pointer === event.pointerId) finish(progressAt(event)); }}
        onPointerCancel={() => finish(0)}
        onKeyDown={key}
        onBlur={() => { if (!drag.current) setMoved(0); }}
      >
        {busy ? <LoaderCircle aria-hidden="true" /> : <Arrow aria-hidden="true" />}
      </div>
    </div>
  );
}
