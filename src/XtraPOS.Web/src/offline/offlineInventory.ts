import { createInventoryClient, type InventoryItem, type InventoryLookup, type InventorySession } from "../api/inventory";
import { SetupClientError } from "../api/client";
import type { DeviceSession } from "../types/setup";
import { normalizeDigits } from "./arabicSearch";
import { isOnline, reportUnreachable } from "./connection";
import { requireOnline } from "./onlineRequired";
import { offlineItems } from "./snapshot";
import { offlineStore } from "./store";

/**
 * الجرد على الحاسوب التابع دون اتصال (المرحلة 3، 21 ديسمبر 2026): جلسة الجرد التي فُتحت وهو متصل تُحفظ على الجهاز
 * بأصنافها، فيكمل العدّ دون اتصال. طابور العدّ في شاشة الجرد نفسها يحفظ ويعيد الإرسال حتى يعود الاتصال.
 * بدء جرد جديد وتثبيته يحتاجان المركز.
 */
type InventoryClient = ReturnType<typeof createInventoryClient>;

const START_REASON = "بدء جرد جديد يحتاج اتصالاً بالمركز. جرد مفتوح من قبل على هذا الجهاز يمكن إكماله دون اتصال.";
const FINALIZE_REASON = "تثبيت الجرد يحتاج اتصالاً بالمركز، وبعد أن يُرسل كل العدّ المحفوظ.";
const SESSION_REASON = "جلسة الجرد هذه غير محفوظة على هذا الجهاز. افتحها مرة وأنت متصل، ثم يمكنك إكمالها دون اتصال.";
const NOT_SAVED_REASON = "إعدادات الجرد غير محفوظة على هذا الجهاز بعد. افتح شاشة الجرد مرة وأنت متصل.";

/** خطأ «لا اتصال» بلا رمز حالة: طابور العدّ يعيد المحاولة تلقائياً ولا يتراجع عن العدّ. */
export class InventoryOfflineError extends Error {
  constructor() {
    super("لا اتصال بالمركز. العدّ محفوظ على هذا الجهاز وسيُرسل عند عودة الاتصال.");
  }
}

interface SavedSession {
  session: InventorySession;
  items: InventoryItem[];
}

const sessionKey = (sessionId: string) => `session:${sessionId}`;

function needsConnection(reason: string): never {
  requireOnline(reason);
  throw new SetupClientError(reason);
}

async function online<T>(call: () => Promise<T>): Promise<{ ok: true; value: T } | { ok: false }> {
  if (!isOnline()) return { ok: false };
  try {
    return { ok: true, value: await call() };
  } catch (error) {
    if (!(error instanceof TypeError) && isOnline()) throw error;
    reportUnreachable();
    return { ok: false };
  }
}

/** يدمج أصنافاً عادت من المركز (بعد العدّ) في الجلسة المحفوظة، فتبقى صحيحة إن أُعيد فتحها دون اتصال. */
async function mergeSaved(sessionId: string, session: InventorySession | undefined, items: InventoryItem[]) {
  const store = offlineStore();
  const saved = await store.get<SavedSession>("inventory", sessionKey(sessionId));
  if (!saved) return;
  const byId = new Map(items.map((item) => [item.itemId, item]));
  await store.put("inventory", sessionKey(sessionId), {
    session: session ?? saved.session,
    items: saved.items.map((item) => byId.get(item.itemId) ?? item),
  });
}

/** بحث صنف في جلسة محفوظة: برقمه، أو برقم عبوته فيتحول للوحدة (كما في المركز). */
export function lookupSaved(saved: SavedSession, catalog: { itemId: string; itemNumber: string; units: { internalUnitItemNumber: string | null }[] }[], code: string): InventoryLookup {
  const number = normalizeDigits(code).toLocaleLowerCase();
  const inSession = (value: string) => saved.items.find((item) => item.itemNumber.toLocaleLowerCase() === value);
  const toLookup = (item: InventoryItem, converted: boolean): InventoryLookup => ({
    itemId: item.itemId,
    itemNumber: item.itemNumber,
    itemName: item.itemName ?? item.itemNumber,
    scannedItemNumber: code.trim(),
    convertedFromPackage: converted,
    inSession: true,
    isCounted: item.isCounted,
    countedQuantity: item.countedQuantity,
  });
  const direct = inSession(number);
  if (direct) return toLookup(direct, false);
  const scanned = catalog.find((item) => item.itemNumber.toLocaleLowerCase() === number);
  for (const unit of scanned?.units ?? []) {
    const target = unit.internalUnitItemNumber ? inSession(unit.internalUnitItemNumber.toLocaleLowerCase()) : undefined;
    if (target) return toLookup(target, true);
  }
  throw Object.assign(new SetupClientError(scanned ? "الصنف ليس ضمن هذا الجرد." : "الصنف غير موجود."), { status: 404 });
}

/** عميل الجرد للحاسوب التابع: من المركز، والجلسة المحفوظة دون اتصال. غيره (ومن يجرد فرعاً آخر) كما هو. */
export function inventoryClientFor(session: DeviceSession, branchId = ""): InventoryClient {
  const base = createInventoryClient(session, branchId);
  if (!session.follower || base.remote) return base;
  const store = offlineStore();
  return {
    ...base,
    async configuration() {
      const result = await online(() => base.configuration());
      if (result.ok) {
        await store.put("inventory", "configuration", result.value).catch(() => undefined);
        return result.value;
      }
      return (await store.get<Awaited<ReturnType<InventoryClient["configuration"]>>>("inventory", "configuration")) ?? needsConnection(NOT_SAVED_REASON);
    },
    async findOpen(type, pages, customInventoryId = "") {
      const key = `open:${type}:${pages.join(",")}:${customInventoryId}`;
      const result = await online(() => base.findOpen(type, pages, customInventoryId));
      if (result.ok) {
        await store.put("inventory", key, result.value).catch(() => undefined);
        return result.value;
      }
      const saved = await store.get<{ session: InventorySession | null }>("inventory", key);
      return saved ?? { session: null };
    },
    async start(type, pages, replaceOpen, customInventoryId = "") {
      const result = await online(() => base.start(type, pages, replaceOpen, customInventoryId));
      if (result.ok) return result.value;
      // جرد مفتوح محفوظ من قبل لهذا النوع والصفحات: يُكمل دون اتصال.
      const saved = await store.get<{ session: InventorySession | null }>("inventory", `open:${type}:${pages.join(",")}:${customInventoryId}`);
      if (saved?.session && !replaceOpen && (await store.get("inventory", sessionKey(saved.session.sessionId)))) {
        return { session: saved.session, resumed: true };
      }
      return needsConnection(START_REASON);
    },
    async items(sessionId) {
      const result = await online(() => base.items(sessionId));
      if (result.ok) {
        await store.put("inventory", sessionKey(sessionId), result.value).catch(() => undefined);
        return result.value;
      }
      return (await store.get<SavedSession>("inventory", sessionKey(sessionId))) ?? needsConnection(SESSION_REASON);
    },
    async lookup(sessionId, code) {
      const result = await online(() => base.lookup(sessionId, code));
      if (result.ok) return result.value;
      const saved = await store.get<SavedSession>("inventory", sessionKey(sessionId));
      if (!saved) needsConnection(SESSION_REASON);
      return lookupSaved(saved, await offlineItems(), code);
    },
    async count(sessionId, itemId, quantity, background = false) {
      const result = await online(() => base.count(sessionId, itemId, quantity, background));
      if (!result.ok) throw new InventoryOfflineError();
      if (result.value.item) await mergeSaved(sessionId, result.value.session, [result.value.item]).catch(() => undefined);
      return result.value;
    },
    async countBatch(sessionId, items, timeoutMs) {
      const result = await online(() => base.countBatch(sessionId, items, timeoutMs));
      if (!result.ok) throw new InventoryOfflineError();
      await mergeSaved(sessionId, result.value.session, result.value.items).catch(() => undefined);
      return result.value;
    },
    async finalize(sessionId, counts) {
      const result = await online(() => base.finalize(sessionId, counts));
      if (result.ok) {
        await store.delete("inventory", sessionKey(sessionId)).catch(() => undefined);
        return result.value;
      }
      return needsConnection(FINALIZE_REASON);
    },
  };
}
