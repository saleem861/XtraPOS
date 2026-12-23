import { useEffect, useRef, useState, type PointerEvent } from "react";
import type { GeoPoint } from "../api/branchLocations";
import "./branchLocations.css";

const TILE = 256;
const MIN_ZOOM = 8;
const MAX_ZOOM = 19;
/** حركة أقل من هذا نقرة وليست سحباً. */
const TAP_PIXELS = 6;

function worldPixel(point: GeoPoint, zoom: number) {
  const scale = TILE * 2 ** zoom;
  const sin = Math.sin((point.latitude * Math.PI) / 180);
  return {
    x: ((point.longitude + 180) / 360) * scale,
    y: (0.5 - Math.log((1 + sin) / (1 - sin)) / (4 * Math.PI)) * scale,
  };
}

function pointAt(x: number, y: number, zoom: number): GeoPoint {
  const scale = TILE * 2 ** zoom;
  const n = Math.PI - (2 * Math.PI * y) / scale;
  return { longitude: (x / scale) * 360 - 180, latitude: (180 / Math.PI) * Math.atan(Math.sinh(n)) };
}

/** كم بكسل يساوي هذا العدد من الأمتار عند هذا المكان. */
function pixels(meters: number, latitude: number, zoom: number) {
  return (meters * TILE * 2 ** zoom) / (40075016.686 * Math.cos((latitude * Math.PI) / 180));
}

/**
 * خريطة بسيطة من بلاطات OpenStreetMap. الدبوس ثابت في الوسط: السحب يحرك الخريطة تحته، والنقر ينقله إلى مكان النقر.
 * range: دائرة النطاق المسموح بالمتر.
 */
export function BranchMap({ point, saved, range, startZoom = 18, onPick }: { point: GeoPoint; saved: boolean; range?: number; startZoom?: number; onPick: (next: GeoPoint) => void }) {
  const box = useRef<HTMLDivElement | null>(null);
  const drag = useRef<{ id: number; x: number; y: number; center: { x: number; y: number }; moved: boolean } | null>(null);
  const [zoom, setZoom] = useState(startZoom);
  const [size, setSize] = useState({ w: 360, h: 300 });

  useEffect(() => {
    const element = box.current;
    if (!element) return;
    const measure = () => setSize({ w: element.clientWidth || 360, h: element.clientHeight || 300 });
    measure();
    window.addEventListener("resize", measure);
    return () => window.removeEventListener("resize", measure);
  }, []);

  const center = worldPixel(point, zoom);
  const left = center.x - size.w / 2;
  const top = center.y - size.h / 2;
  const tiles: { key: string; src: string; x: number; y: number }[] = [];
  const max = 2 ** zoom;
  for (let tx = Math.floor(left / TILE); tx <= Math.floor((left + size.w) / TILE); tx += 1) {
    for (let ty = Math.floor(top / TILE); ty <= Math.floor((top + size.h) / TILE); ty += 1) {
      if (ty < 0 || ty >= max) continue;
      const wrapped = ((tx % max) + max) % max;
      tiles.push({ key: `${zoom}/${tx}/${ty}`, src: `https://tile.openstreetmap.org/${zoom}/${wrapped}/${ty}.png`, x: tx * TILE - left, y: ty * TILE - top });
    }
  }

  function move(event: PointerEvent<HTMLDivElement>) {
    const start = drag.current;
    if (!start || start.id !== event.pointerId) return;
    const dx = event.clientX - start.x;
    const dy = event.clientY - start.y;
    if (!start.moved && Math.hypot(dx, dy) < TAP_PIXELS) return;
    start.moved = true;
    onPick(pointAt(start.center.x - dx, start.center.y - dy, zoom));
  }

  function release(event: PointerEvent<HTMLDivElement>) {
    const start = drag.current;
    if (!start || start.id !== event.pointerId) return;
    drag.current = null;
    if (start.moved) return;
    const rect = event.currentTarget.getBoundingClientRect();
    onPick(pointAt(left + (event.clientX - rect.left), top + (event.clientY - rect.top), zoom));
  }

  const circle = range ? pixels(range, point.latitude, zoom) * 2 : 0;
  return (
    <div
      ref={box}
      className="branch-map"
      role="application"
      aria-label="الخريطة: اسحبها أو انقر لتحريك الدبوس"
      onPointerDown={(event) => {
        if (drag.current || event.button > 0) return;
        event.currentTarget.setPointerCapture?.(event.pointerId);
        drag.current = { id: event.pointerId, x: event.clientX, y: event.clientY, center, moved: false };
      }}
      onPointerMove={move}
      onPointerUp={release}
      onPointerCancel={() => { drag.current = null; }}
    >
      {tiles.map((tile) => <img key={tile.key} src={tile.src} alt="" draggable={false} style={{ left: tile.x, top: tile.y }} />)}
      {circle ? <span className="branch-map-range" style={{ left: size.w / 2, top: size.h / 2, width: circle, height: circle }} /> : null}
      <span className={saved ? "branch-map-pin is-saved" : "branch-map-pin"} style={{ left: size.w / 2, top: size.h / 2 }} />
      <div className="branch-map-zoom" onPointerDown={(event) => event.stopPropagation()}>
        <button type="button" aria-label="تكبير" onClick={() => setZoom((value) => Math.min(MAX_ZOOM, value + 1))}>+</button>
        <button type="button" aria-label="تصغير" onClick={() => setZoom((value) => Math.max(MIN_ZOOM, value - 1))}>−</button>
      </div>
      <span className="branch-map-credit">© OpenStreetMap</span>
    </div>
  );
}
