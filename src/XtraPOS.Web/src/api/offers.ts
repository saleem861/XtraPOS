import type { SaleOffer } from "../cart/offers";
import { offlineStore } from "../offline/store";
import type { DeviceSession } from "../types/setup";
import { deviceHeaders } from "./client";

export interface OfferItemInfo {
  itemId: string;
  itemNumber: string;
  itemName: string | null;
  price: number | null;
  /** null دون صلاحية «مشاهدة الأرباح» أو دون تكلفة معروفة. */
  cost: number | null;
  /** صنف الميزان: وحدته هي وحدة المخزون (الوقية)، ويُحسب منه ما يُوزن بالميزان. */
  weighed: boolean;
}

export interface OfferBranch { branchId: string; branchName: string | null }

export interface OfferDefinition {
  offerId: string;
  name: string;
  price: number;
  maxPerSale: number | null;
  startDate: string;
  endDate: string;
  isActive: boolean;
  branches: OfferBranch[];
  components: { quantity: number; items: OfferItemInfo[] }[];
  createdByName: string | null;
  updatedByName: string | null;
}

export interface OffersConfig {
  today: string;
  seeProfit: boolean;
  branches: OfferBranch[];
  offers: OfferDefinition[];
}

export interface OfferSave {
  offerId: string | null;
  name: string;
  price: number;
  components: { quantity: number; itemIds: string[] }[];
  branchIds: string[];
  maxPerSale: number | null;
  startDate: string;
  endDate: string;
  isActive: boolean;
}

export interface OfferReportLine {
  name: string | null;
  count: number;
  invoices: number;
  sales: number;
  discount: number;
  profit: number | null;
  chances: number | null;
  rate: number | null;
}

export interface OffersReport {
  from: string;
  to: string;
  seeProfit: boolean;
  offers: {
    offerId: string;
    startDate: string | null;
    endDate: string | null;
    price: number | null;
    isActive: boolean;
    total: OfferReportLine;
    sellers: OfferReportLine[];
    branches: OfferReportLine[];
  }[];
}

export function createOffersClient(session: DeviceSession) {
  async function call<T>(path: string, init?: { method?: string; body?: unknown; background?: boolean }): Promise<T> {
    let response: Response;
    try {
      response = await fetch(`/api/offers${path}`, {
        method: init?.method ?? "GET",
        credentials: "include",
        headers: {
          ...deviceHeaders(session),
          ...(init?.body === undefined ? {} : { "Content-Type": "application/json" }),
          ...(init?.background ? { "X-XtraPOS-Background": "1" } : {}),
        },
        body: init?.body === undefined ? undefined : JSON.stringify(init.body),
      });
    } catch {
      throw new Error("تعذر الاتصال بالخادم.");
    }
    const body = (await response.json().catch(() => ({}))) as T & { message?: string };
    if (!response.ok) throw new Error(body.message || (response.status === 403 ? "هذه الشاشة للمدير والمشرف فقط." : "تعذر تنفيذ الطلب."));
    return body;
  }

  return {
    config: () => call<OffersConfig>("/"),
    save: (offer: OfferSave) => call<OffersConfig>("/", { method: "POST", body: offer }),
    setActive: (offerId: string, active: boolean) => call<OffersConfig>(`/${offerId}/active`, { method: "PUT", body: { active } }),
    remove: (offerId: string) => call<OffersConfig>(`/${offerId}`, { method: "DELETE" }),
    items: (query: string) => call<{ items: OfferItemInfo[] }>(`/items?q=${encodeURIComponent(query)}`),
    report: (from: string, to: string) => call<OffersReport>(`/report?from=${from}&to=${to}`),
    current: () => call<{ now?: string; offers?: SaleOffer[] }>("/current", { background: true }),
  };
}

/** عروض شاشة البيع، وفرق ساعة الجهاز عن الخادم (اليوم يُحسب بساعة الخادم، فساعة خاطئة لا تعطّل البيع). */
export interface SavedOffers {
  offers: SaleOffer[];
  skewMs: number;
}

export const NO_OFFERS: SavedOffers = { offers: [], skewMs: 0 };

const savedKey = (session: DeviceSession) => `offers:${session.branchId}`;

/** المحفوظ على الجهاز: يعمل العرض من أول لحظة ودون اتصال. */
export async function savedOffers(session: DeviceSession): Promise<SavedOffers> {
  const saved = await offlineStore().get<SavedOffers>("meta", savedKey(session)).catch(() => undefined);
  return saved && Array.isArray(saved.offers) ? saved : NO_OFFERS;
}

/** يقرأ العروض من الخادم ويحفظها. null = لا رد مفهوم، فيبقى المحفوظ. */
export async function loadOffers(session: DeviceSession): Promise<SavedOffers | null> {
  try {
    const result = await createOffersClient(session).current();
    if (!Array.isArray(result.offers)) return null;
    const server = result.now ? Date.parse(result.now) : NaN;
    const loaded = { offers: result.offers, skewMs: Number.isFinite(server) ? server - Date.now() : 0 };
    // الحفظ في الخلفية: تخزين بطيء أو معطّل لا يؤخر العرض.
    void offlineStore().put("meta", savedKey(session), loaded).catch(() => undefined);
    return loaded;
  } catch {
    return null;
  }
}
