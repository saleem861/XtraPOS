import { deviceHeaders } from "../api/client";
import type { DeviceSession } from "../types/setup";
import { offlineStore } from "./store";

/** سعر نوع سعر لهذا الفرع (سعر الفرع إن وُجد، وإلا السعر العام). */
export interface OfflineItemPrice {
  priceTypeId: string;
  priceCode: string;
  price: number;
  priceSource: string;
}

/** صنف كما يُحفظ على الجهاز التابع للعمل دون اتصال (بلا تكلفة). */
export interface OfflineItem {
  itemId: string;
  itemNumber: string;
  itemName: string;
  nameStrict: string;
  nameLoose: string;
  itemType: string | null;
  classification: string | null;
  isActive: boolean;
  isProhibited: boolean;
  units: { unitsPerPackage: number; internalUnitItemNumber: string | null; isBaseUnit: boolean }[];
  /** نسخة قديمة قبل المرحلة 2 لا تحمل الأسعار: تُكمل في التحديث التالي. */
  prices?: OfflineItemPrice[];
  updatedAt: string;
}

export interface OfflineItemPage {
  items: OfflineItem[];
  next: string | null;
}

/** حالة مزامنة كيان: متى حُدّث آخر مرة، وكم سجلاً. */
export interface SyncMark {
  syncedAt: string;
  count: number;
}

export type SyncEntity = "items";

const syncKey = (entity: SyncEntity) => `sync:${entity}`;

export async function readSyncMark(entity: SyncEntity): Promise<SyncMark | undefined> {
  return offlineStore().get<SyncMark>("meta", syncKey(entity));
}

export type ItemPageLoader = (after: string | null) => Promise<OfflineItemPage>;

export function itemPageLoader(session: DeviceSession): ItemPageLoader {
  return async (after) => {
    const params = new URLSearchParams({ take: "2000" });
    if (after) params.set("after", after);
    const response = await fetch(`/api/items/offline-snapshot?${params}`, {
      credentials: "include",
      // طلب خلفي: لا يظهر انتظاراً، ولا نافذة «يحتاج اتصالاً» إن انقطع.
      headers: { ...deviceHeaders(session), "X-XtraPOS-Background": "1" },
    });
    if (!response.ok) throw new Error(`items snapshot ${response.status}`);
    return (await response.json()) as OfflineItemPage;
  };
}

/**
 * ينزّل كل الأصناف صفحة صفحة، ويستبدل المحفوظ بها في النهاية فقط: انقطاع في المنتصف يُبقي النسخة السابقة كاملة.
 * الأصناف التي حُذفت من المركز تُحذف من الجهاز.
 */
export async function syncItems(load: ItemPageLoader, now = () => new Date()): Promise<SyncMark> {
  const downloaded: OfflineItem[] = [];
  let after: string | null = null;
  for (let guard = 0; guard < 10_000; guard += 1) {
    const page: OfflineItemPage = await load(after);
    downloaded.push(...page.items);
    if (!page.next || page.items.length === 0) break;
    after = page.next;
  }

  const store = offlineStore();
  const keep = new Set(downloaded.map((item) => item.itemId));
  const stale = (await store.keys("items")).filter((key) => !keep.has(key));
  await store.putMany("items", downloaded.map((item) => [item.itemId, item] as const));
  for (const key of stale) await store.delete("items", key);
  const mark = { syncedAt: now().toISOString(), count: downloaded.length };
  await store.put("meta", syncKey("items"), mark);
  return mark;
}

export async function offlineItems(): Promise<OfflineItem[]> {
  return offlineStore().all<OfflineItem>("items");
}
