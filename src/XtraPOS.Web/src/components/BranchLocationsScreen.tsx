import { Crosshair, MapPin } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { createBranchLocationClient, currentPosition, type BranchLocation, type GeoPoint } from "../api/branchLocations";
import type { DeviceSession } from "../types/setup";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./branchLocations.css";

function errorText(error: unknown, fallback: string): string {
  return error instanceof Error ? error.message || fallback : fallback;
}

const TILE = 256;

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

/** خريطة بسيطة من بلاطات OpenStreetMap: النقر يضع الدبوس في المكان الصحيح إن لم يكن GPS دقيقاً. */
function TileMap({ point, saved, onPick }: { point: GeoPoint; saved: boolean; onPick: (next: GeoPoint) => void }) {
  const box = useRef<HTMLDivElement | null>(null);
  const [zoom, setZoom] = useState(18);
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

  return (
    <div
      ref={box}
      className="branch-map"
      role="application"
      aria-label="الخريطة: انقر لتحريك الدبوس"
      onClick={(event) => {
        const rect = event.currentTarget.getBoundingClientRect();
        onPick(pointAt(left + (event.clientX - rect.left), top + (event.clientY - rect.top), zoom));
      }}
    >
      {tiles.map((tile) => <img key={tile.key} src={tile.src} alt="" draggable={false} style={{ left: tile.x, top: tile.y }} />)}
      <span className={saved ? "branch-map-pin is-saved" : "branch-map-pin"} style={{ left: size.w / 2, top: size.h / 2 }} />
      <div className="branch-map-zoom" onClick={(event) => event.stopPropagation()}>
        <button type="button" aria-label="تكبير" onClick={() => setZoom((value) => Math.min(19, value + 1))}>+</button>
        <button type="button" aria-label="تصغير" onClick={() => setZoom((value) => Math.max(12, value - 1))}>−</button>
      </div>
      <span className="branch-map-credit">© OpenStreetMap</span>
    </div>
  );
}

/**
 * «تحديد المواقع» في الإعدادات (طلب المالك 17 ديسمبر 2026) للمدير والمشرف:
 * يختار الفرع (أو المخزن)، يضغط «تحديد الموقع» وهو داخل المحل، يرى المكان على الخريطة، ثم «تثبيت الموقع».
 * يُستعمل الموقع لتحذير من يبدأ جرد فرع وهو موجود في فرع آخر.
 */
export function BranchLocationsScreen({ session, context, onBack }: { session: DeviceSession; context?: string; onBack: () => void }) {
  const client = useMemo(() => createBranchLocationClient(session), [session]);
  const [branches, setBranches] = useState<BranchLocation[] | null>(null);
  const [notice, setNotice] = useState("");
  const [chosen, setChosen] = useState<BranchLocation | null>(null);
  const [point, setPoint] = useState<GeoPoint | null>(null);
  const [locating, setLocating] = useState(false);
  const [saving, setSaving] = useState(false);
  const [message, setMessage] = useState("");
  const [error, setError] = useState("");

  const load = useCallback(async () => {
    try {
      const value = await client.list();
      setBranches(value.branches);
      setNotice(value.notice ?? "");
      return value.branches;
    } catch (failure) {
      setBranches([]);
      setNotice(errorText(failure, "تعذر تحميل مواقع الفروع."));
      return [];
    }
  }, [client]);

  useEffect(() => { void load(); }, [load]);

  function open(entry: BranchLocation) {
    setChosen(entry);
    setMessage("");
    setError("");
    setPoint(entry.latitude != null && entry.longitude != null ? { latitude: entry.latitude, longitude: entry.longitude } : null);
  }

  async function locate() {
    setError("");
    setMessage("");
    setLocating(true);
    const found = await currentPosition(15000);
    setLocating(false);
    if (!found) {
      setError("تعذر تحديد موقعك. اسمح للمتصفح باستخدام الموقع وشغّل GPS، ثم أعد المحاولة.");
      return;
    }
    setPoint(found);
    if (found.accuracy != null && found.accuracy > 100) {
      setMessage(`دقة الموقع حوالي ${Math.round(found.accuracy)} متر. إن لم يكن الدبوس على المحل فانقر مكانه على الخريطة.`);
    }
  }

  async function save(clear = false) {
    if (!chosen || (!clear && !point)) return;
    setError("");
    setMessage("");
    setSaving(true);
    try {
      await client.save(chosen.branchId, clear ? null : point);
      const list = await load();
      const fresh = list.find((entry) => entry.branchId === chosen.branchId) ?? null;
      setChosen(fresh);
      if (clear) setPoint(null);
      setMessage(clear ? `حُذف موقع ${chosen.branchName}.` : `تم تثبيت موقع ${chosen.branchName}.`);
    } catch (failure) {
      setError(errorText(failure, "تعذر حفظ موقع الفرع."));
    } finally {
      setSaving(false);
    }
  }

  if (chosen) {
    const savedHere = point != null && chosen.latitude != null && chosen.longitude != null
      && Math.abs(point.latitude - chosen.latitude) < 1e-6 && Math.abs(point.longitude - chosen.longitude) < 1e-6;
    return (
      <section className="card settings-screen branch-locations">
        <ScreenHeader title={`موقع ${chosen.branchName}`} context={context} onBack={() => { setChosen(null); setPoint(null); setMessage(""); setError(""); }} />
        <p className="inventory-hint">قف داخل المحل واضغط «تحديد الموقع»، ثم «تثبيت الموقع». يمكنك النقر على الخريطة لتصحيح مكان الدبوس.</p>
        {point ? <TileMap point={point} saved={savedHere} onPick={setPoint} /> : null}
        {point ? <p className="branch-location-coords">{point.latitude.toFixed(6)}, {point.longitude.toFixed(6)}</p> : <p className="inventory-hint">لم يُحدَّد موقع لهذا الفرع بعد.</p>}
        {message ? <p className="inventory-hint" role="status">{message}</p> : null}
        {error ? <p className="form-error" role="alert">{error}</p> : null}
        <div className="branch-location-actions">
          <button type="button" className="ghost-button" disabled={locating || saving} onClick={() => void locate()}>
            <Crosshair aria-hidden="true" /> {locating ? "جاري تحديد الموقع..." : "تحديد الموقع"}
          </button>
          <button type="button" className="primary-button" disabled={!point || savedHere || locating || saving} onClick={() => void save()}>
            {saving ? "جاري الحفظ..." : "تثبيت الموقع"}
          </button>
          {chosen.latitude != null ? (
            <button type="button" className="ghost-button" disabled={locating || saving} onClick={() => void save(true)}>حذف الموقع</button>
          ) : null}
        </div>
        {chosen.setAt ? (
          <p className="inventory-hint">آخر تثبيت: {new Date(chosen.setAt).toLocaleString("ar", { dateStyle: "medium", timeStyle: "short" })}{chosen.setBy ? ` · ${chosen.setBy}` : ""}</p>
        ) : null}
      </section>
    );
  }

  return (
    <section className="card settings-screen branch-locations">
      <ScreenHeader title="تحديد المواقع" context={context} onBack={onBack} />
      <p className="inventory-hint">اختر الفرع لتحديد موقعه على الخريطة. يُحذَّر من يجرد فرعاً وهو موجود في فرع آخر.</p>
      {notice ? <p className="inventory-hint is-warning">{notice}</p> : null}
      {branches === null ? <Waiting compact label="جاري تحميل الفروع..." /> : (
        <div className="home-nav branch-locations-list">
          {branches.map((entry) => (
            <button key={entry.branchId} type="button" className="home-nav-card" onClick={() => open(entry)}>
              <span className="home-nav-icon" aria-hidden="true"><MapPin /></span>
              <span>
                <strong>{entry.branchName}</strong>
                {entry.latitude != null ? <small className="is-set">الموقع مثبّت</small> : <small className="is-missing">لم يُحدَّد الموقع</small>}
              </span>
            </button>
          ))}
        </div>
      )}
    </section>
  );
}
