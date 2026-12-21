import { deviceHeaders, SetupClientError } from "../api/client";
import {
  createTransferClient,
  TransferOfflineError,
  type TransferDetail,
  type TransferFilters,
  type TransferItemInfo,
} from "../api/transfers";
import type { DeviceSession } from "../types/setup";
import { normalizeDigits, normalizeLoose, normalizeStrict } from "./arabicSearch";
import { isOnline, reportUnreachable } from "./connection";
import { requireOnline } from "./onlineRequired";
import { enqueue, type OutboxEntry, type SendResult } from "./outbox";
import { offlineItems, type OfflineItem } from "./snapshot";
import { uploadGrantHeaders } from "./backgroundUpload";
import { offlineStore } from "./store";

/**
 * التحويل بين الفروع على الحاسوب التابع دون اتصال (المرحلة 4، 21 ديسمبر 2026).
 * تثبيت التحويل دون اتصال كان موجوداً (inventory/transferOutbox.ts). هنا: فتح شاشة التحويل والبحث عن الأصناف
 * من المحفوظ، وعرض آخر قائمة وتحويل معروفين، وتأكيد استلام تحويل وارد يُحفظ في الطابور ويُرسل عند عودة الاتصال.
 * إلغاء التثبيت والحذف يحتاجان المركز.
 */
export const TRANSFER_RECEIVE_KIND = "transfer-receive";
/** تحويل ثُبّت دون اتصال: يُحفظ ويُثبَّت على المركز بطلب واحد (من الصفحة أو عامل الخدمة في الخلفية). */
export const TRANSFER_SEND_KIND = "transfer-send";
export const OFFLINE_RECEIVED_TEXT = "تم تأكيد الاستلام دون اتصال — يُرسل للمركز عند عودة الاتصال";

type TransferClient = ReturnType<typeof createTransferClient>;

const SETUP_REASON = "بيانات التحويل (الفروع والنقاط) غير محفوظة على هذا الجهاز بعد. افتح شاشة التحويل مرة وأنت متصل.";
const LIST_REASON = "قائمة التحويلات هذه غير محفوظة على هذا الجهاز. اعرضها مرة وأنت متصل.";
const DETAIL_REASON = "هذا التحويل غير محفوظ على هذا الجهاز. افتحه مرة وأنت متصل.";
const UNSEND_REASON = "إلغاء تثبيت التحويل يحتاج اتصالاً بالمركز.";
const REMOVE_REASON = "حذف التحويل يحتاج اتصالاً بالمركز.";

function needsConnection(reason: string): never {
  requireOnline(reason);
  throw new SetupClientError(reason);
}

/** نداء للمركز؛ null إن لم يصل (لا اتصال، أو المركز متوقف). رفض واضح من المركز يبقى كما هو. */
async function reach<T>(call: () => Promise<T>): Promise<T | null> {
  if (!isOnline()) return null;
  try {
    return await call();
  } catch (error) {
    if (!(error instanceof TransferOfflineError) && !(error instanceof TypeError)) throw error;
    reportUnreachable();
    return null;
  }
}

const listKey = (filters: TransferFilters, incoming: boolean) =>
  incoming ? "transfers:incoming" : `transfers:list:${filters.from}|${filters.to}|${filters.fromBranchId}|${filters.toBranchId}|${filters.status}`;
export const detailKey = (transferId: string) => `transfers:detail:${transferId}`;

async function remember<T>(key: string, value: T): Promise<T> {
  await offlineStore().put("meta", key, value).catch(() => undefined);
  return value;
}

/** صنف التحويل من الأصناف المحفوظة: العبوة تُعرض بوحدتها الداخلية، والكمية لدى الفرع غير معروفة دون اتصال. */
export function transferItemFrom(item: OfflineItem, catalog: OfflineItem[]): TransferItemInfo {
  const unit = item.units.find((candidate) => candidate.internalUnitItemNumber && candidate.unitsPerPackage > 1);
  const owner = unit?.internalUnitItemNumber ? catalog.find((candidate) => candidate.itemNumber === unit.internalUnitItemNumber) : undefined;
  return {
    itemId: item.itemId,
    itemNumber: item.itemNumber,
    itemName: item.itemName,
    valid: item.isActive && !item.isProhibited,
    ownerItemNumber: owner?.itemNumber ?? item.itemNumber,
    ownerItemName: owner?.itemName ?? item.itemName,
    unitsPerItem: owner && unit ? unit.unitsPerPackage : 1,
    onHand: null,
  };
}

export function searchTransferItems(catalog: OfflineItem[], search: string): TransferItemInfo[] {
  const text = search.trim();
  if (!text) return [];
  const number = normalizeDigits(text).toLocaleLowerCase();
  const strict = normalizeStrict(text).toLocaleLowerCase();
  const loose = normalizeLoose(text).toLocaleLowerCase();
  const exact = catalog.filter((item) => item.itemNumber.toLocaleLowerCase() === number);
  const found = exact.length > 0 ? exact : catalog.filter((item) =>
    (strict && item.nameStrict.toLocaleLowerCase().includes(strict))
    || (loose && item.nameLoose.toLocaleLowerCase().includes(loose))
    || item.itemNumber.toLocaleLowerCase().startsWith(number));
  return found.slice(0, 50).map((item) => transferItemFrom(item, catalog));
}

/** تأكيد الاستلام دون اتصال: يُعرض التحويل مستلَماً على الجهاز حتى يصل للمركز. */
export function receivedOffline(detail: TransferDetail, lines: { lineId: string; receivedQuantity: number }[], now = new Date()): TransferDetail {
  const received = new Map(lines.map((line) => [line.lineId, line.receivedQuantity]));
  const result = detail.lines.map((line) => ({ ...line, receivedQuantity: received.get(line.lineId) ?? line.receivedQuantity }));
  return {
    transfer: {
      ...detail.transfer,
      status: "Received",
      statusText: OFFLINE_RECEIVED_TEXT,
      receivedAt: now.toISOString(),
      canReceive: false,
      hasDifference: result.some((line) => line.receivedQuantity !== null && line.receivedQuantity !== line.quantity),
    },
    lines: result,
  };
}

/** عميل التحويل للحاسوب التابع: من المركز، ومن المحفوظ دون اتصال. غيره كما هو. */
export function transferClientFor(session: DeviceSession, userId = ""): TransferClient {
  const base = createTransferClient(session);
  if (!session.follower) return base;
  const store = offlineStore();
  return {
    ...base,
    async setup() {
      const value = await reach(() => base.setup());
      if (value) return remember("transfers:setup", value);
      return (await store.get<Awaited<ReturnType<TransferClient["setup"]>>>("meta", "transfers:setup")) ?? needsConnection(SETUP_REASON);
    },
    async list(filters, incoming = false) {
      const value = await reach(() => base.list(filters, incoming));
      if (value) return remember(listKey(filters, incoming), value);
      return (await store.get<{ transfers: Awaited<ReturnType<TransferClient["list"]>>["transfers"] }>("meta", listKey(filters, incoming)))
        ?? needsConnection(LIST_REASON);
    },
    async get(transferId) {
      const value = await reach(() => base.get(transferId));
      if (value) return remember(detailKey(transferId), value);
      return (await store.get<TransferDetail>("meta", detailKey(transferId))) ?? needsConnection(DETAIL_REASON);
    },
    async save(request) {
      // الحفظ والتثبيت دون اتصال تتولاهما الشاشة (نسخة محلية + inventory/transferOutbox.ts) عند TransferOfflineError.
      const value = await base.save(request);
      return remember(detailKey(value.transfer.transferId), value);
    },
    async sendTransfer(transferId) {
      const value = await base.sendTransfer(transferId);
      return remember(detailKey(transferId), value);
    },
    async receive(transferId, lines) {
      const value = await reach(() => base.receive(transferId, lines));
      if (value) return remember(detailKey(transferId), value);
      const known = await store.get<TransferDetail>("meta", detailKey(transferId));
      if (!known) needsConnection(DETAIL_REASON);
      await enqueue(TRANSFER_RECEIVE_KIND, { transferId, lines }, userId, `transfer-receive:${transferId}`);
      return remember(detailKey(transferId), receivedOffline(known, lines));
    },
    async unsend(transferId) {
      const value = await reach(() => base.unsend(transferId));
      return value ? remember(detailKey(transferId), value) : needsConnection(UNSEND_REASON);
    },
    async remove(transferId) {
      const value = await reach(() => base.remove(transferId));
      return value ?? needsConnection(REMOVE_REASON);
    },
    async items(search, fromBranchId) {
      const value = await reach(() => base.items(search, fromBranchId));
      if (value) return value;
      return { items: searchTransferItems(await offlineItems(), search) };
    },
    async quantities(branchId, itemIds) {
      // كمية المستلِم معلومة فقط: دون اتصال تبقى فارغة.
      return (await reach(() => base.quantities(branchId, itemIds))) ?? { quantities: {} };
    },
    async settings() {
      const value = await reach(() => base.settings());
      if (value) return remember("transfers:settings", value);
      return (await store.get<Awaited<ReturnType<TransferClient["settings"]>>>("meta", "transfers:settings")) ?? needsConnection(SETUP_REASON);
    },
  };
}

/** مُرسِل تأكيد الاستلام المحفوظ. */
export function transferReceiveSender(session: DeviceSession) {
  return async (entry: OutboxEntry): Promise<SendResult> => {
    const { transferId, lines } = entry.payload as { transferId: string; lines: { lineId: string; receivedQuantity: number }[] };
    const response = await fetch(`/api/transfers/${encodeURIComponent(transferId)}/receive`, {
      method: "POST",
      credentials: "include",
      headers: { "Content-Type": "application/json", ...deviceHeaders(session), "X-XtraPOS-Background": "1", ...(await uploadGrantHeaders()) },
      body: JSON.stringify({ lines }),
    });
    if (response.ok) {
      await offlineStore().put("meta", detailKey(transferId), await response.json()).catch(() => undefined);
      return { outcome: "sent" };
    }
    const body = (await response.json().catch(() => ({}))) as { message?: string };
    if (response.status === 401) return { outcome: "retry", reason: "سجّل الدخول متصلاً لإرسال تأكيد الاستلام." };
    if (response.status >= 500 || response.status === 408 || response.status === 429) return { outcome: "retry", reason: body.message || "المركز غير متاح الآن." };
    return { outcome: "rejected", reason: body.message || "رفض المركز تأكيد الاستلام." };
  };
}

/** مُرسِل التحويل المثبّت دون اتصال (inventory/transferOutbox.ts يضعه في الطابور). «كان وصار» يحسبها المركز لحظة الوصول. */
export function transferSendSender(session: DeviceSession) {
  return async (entry: OutboxEntry): Promise<SendResult> => {
    const { transferId, request } = entry.payload as { transferId: string; request: unknown };
    const response = await fetch(`/api/transfers/${encodeURIComponent(transferId)}/offline-send`, {
      method: "POST",
      credentials: "include",
      headers: { "Content-Type": "application/json", ...deviceHeaders(session), "X-XtraPOS-Background": "1", ...(await uploadGrantHeaders()) },
      body: JSON.stringify(request),
    });
    if (response.ok) {
      await offlineStore().put("meta", detailKey(transferId), await response.json()).catch(() => undefined);
      return { outcome: "sent" };
    }
    const body = (await response.json().catch(() => ({}))) as { message?: string };
    if (response.status === 401) return { outcome: "retry", reason: "سجّل الدخول متصلاً لتثبيت التحويل." };
    if (response.status >= 500 || response.status === 408 || response.status === 429) return { outcome: "retry", reason: body.message || "المركز غير متاح الآن." };
    return { outcome: "rejected", reason: body.message || "رفض المركز تثبيت التحويل." };
  };
}
