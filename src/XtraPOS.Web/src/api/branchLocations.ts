import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";

/** «تحديد المواقع»: موقع فرع (أو المخزن) على الخريطة، محفوظ في المركز. */
export interface BranchLocation {
  branchId: string;
  branchName: string;
  warehouse: boolean;
  current: boolean;
  latitude: number | null;
  longitude: number | null;
  setAt: string | null;
  setBy: string | null;
}

export interface GeoPoint {
  latitude: number;
  longitude: number;
  /** دقة GPS بالمتر كما يعطيها المتصفح. */
  accuracy?: number;
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  if (!response.ok) {
    let message = fallback;
    try {
      const body = (await response.json()) as { message?: string };
      if (body.message?.trim()) message = body.message;
    } catch {
      // الرسالة العامة تكفي.
    }
    throw new SetupClientError(message);
  }
  return (await response.json()) as T;
}

export function createBranchLocationClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async list() {
      const response = await fetch("/api/inventory/branch-locations", { headers });
      return readJson<{ branches: BranchLocation[]; notice: string | null }>(response, "تعذر تحميل مواقع الفروع.");
    },
    async save(branchId: string, point: GeoPoint | null) {
      const response = await fetch(`/api/inventory/branch-locations/${encodeURIComponent(branchId)}`, {
        method: "PUT",
        headers: { ...headers, "Content-Type": "application/json" },
        body: JSON.stringify(point ? { latitude: round6(point.latitude), longitude: round6(point.longitude) } : { latitude: null, longitude: null }),
      });
      return readJson<{ saved: boolean }>(response, "تعذر حفظ موقع الفرع.");
    },
  };
}

function round6(value: number) {
  return Math.round(value * 1e6) / 1e6;
}

/** المسافة بالمتر بين نقطتين (هافرساين). */
export function distanceMeters(a: GeoPoint, b: GeoPoint) {
  const radius = 6371000;
  const rad = (deg: number) => (deg * Math.PI) / 180;
  const dLat = rad(b.latitude - a.latitude);
  const dLng = rad(b.longitude - a.longitude);
  const h = Math.sin(dLat / 2) ** 2 + Math.cos(rad(a.latitude)) * Math.cos(rad(b.latitude)) * Math.sin(dLng / 2) ** 2;
  return 2 * radius * Math.asin(Math.min(1, Math.sqrt(h)));
}

/** يُعدّ الجهاز «في الفرع» إذا كان على بعد هذا أو أقل من الموقع المحفوظ (أو دقة GPS إن كانت أوسع). */
export const AT_BRANCH_METERS = 150;
/** موقع أقل دقة من هذا (حاسوب بلا GPS مثلاً) لا يُبنى عليه تحذير. */
export const MAX_ACCURACY_METERS = 300;

/**
 * الفرع الذي يقف فيه الجهاز الآن، إن كان فرعاً غير الذي اختاره للجرد. لا تحذير إذا كان الموقع غير دقيق،
 * أو لم يُحفظ موقع لأي فرع قريب، أو كان أقرب فرع هو نفسه المختار.
 */
export function wrongBranchAt(position: GeoPoint, chosenBranchId: string, locations: BranchLocation[]): BranchLocation | null {
  if (position.accuracy != null && position.accuracy > MAX_ACCURACY_METERS) return null;
  const limit = Math.max(AT_BRANCH_METERS, position.accuracy ?? 0);
  let nearest: { entry: BranchLocation; meters: number } | null = null;
  for (const entry of locations) {
    if (entry.latitude == null || entry.longitude == null) continue;
    const meters = distanceMeters(position, { latitude: entry.latitude, longitude: entry.longitude });
    if (meters > limit) continue;
    if (!nearest || meters < nearest.meters) nearest = { entry, meters };
  }
  if (!nearest || nearest.entry.branchId === chosenBranchId) return null;
  // فرعان بنفس الاسم (صفوف مكررة في المركز) يُعدّان نفس المكان.
  const chosen = locations.find((entry) => entry.branchId === chosenBranchId);
  if (chosen && chosen.branchName.trim() === nearest.entry.branchName.trim()) return null;
  return nearest.entry;
}

/** تحذير الجرد: إما الجهاز داخل فرع آخر، أو بعيد عن الفرع المختار نفسه (طلب المالك 21 ديسمبر 2026). */
export type StocktakeLocationWarning =
  | { kind: "otherBranch"; branch: BranchLocation }
  | { kind: "far"; meters: number };

/**
 * يُحذَّر من يجرد فرعاً محفوظ موقعه وهو أبعد من max(150 م، دقة GPS) عنه، حتى لو لم يكن قرب أي فرع آخر.
 * إن كان داخل فرع آخر محفوظ يُسمّى ذلك الفرع. لا تحذير إن كان الموقع غير دقيق أو لم يُحفظ موقع الفرع المختار.
 */
export function stocktakeLocationWarning(position: GeoPoint, chosenBranchId: string, locations: BranchLocation[]): StocktakeLocationWarning | null {
  if (position.accuracy != null && position.accuracy > MAX_ACCURACY_METERS) return null;
  const other = wrongBranchAt(position, chosenBranchId, locations);
  if (other) return { kind: "otherBranch", branch: other };
  const chosen = locations.find((entry) => entry.branchId === chosenBranchId);
  if (!chosen) return null;
  // الفرع المختار أو صف مكرر بنفس اسمه يحمل الموقع.
  const saved = [chosen, ...locations.filter((entry) => entry.branchName.trim() === chosen.branchName.trim())]
    .filter((entry) => entry.latitude != null && entry.longitude != null)
    .map((entry) => distanceMeters(position, { latitude: entry.latitude as number, longitude: entry.longitude as number }));
  if (saved.length === 0) return null;
  const meters = Math.min(...saved);
  const limit = Math.max(AT_BRANCH_METERS, position.accuracy ?? 0);
  return meters > limit ? { kind: "far", meters } : null;
}

/** «نحو 350 متر» أو «نحو 2.4 كم». */
export function formatDistance(meters: number) {
  if (meters < 1000) return `${Math.round(meters / 10) * 10} متر`;
  return `${(Math.round(meters / 100) / 10).toLocaleString("en-US")} كم`;
}

/** موقع الجهاز الحالي من المتصفح؛ null إن رُفض الإذن أو تعذر خلال المهلة. */
export function currentPosition(timeoutMs = 10000): Promise<GeoPoint | null> {
  return new Promise((resolve) => {
    if (typeof navigator === "undefined" || !navigator.geolocation) { resolve(null); return; }
    let done = false;
    const finish = (value: GeoPoint | null) => { if (!done) { done = true; resolve(value); } };
    const timer = setTimeout(() => finish(null), timeoutMs + 1000);
    navigator.geolocation.getCurrentPosition(
      (position) => {
        clearTimeout(timer);
        finish({ latitude: position.coords.latitude, longitude: position.coords.longitude, accuracy: position.coords.accuracy });
      },
      () => { clearTimeout(timer); finish(null); },
      { enableHighAccuracy: true, timeout: timeoutMs, maximumAge: 60000 },
    );
  });
}
