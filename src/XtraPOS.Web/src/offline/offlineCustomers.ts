import { deviceHeaders, SetupClientError } from "../api/client";
import { createCustomerClient, mapClassification, type CustomerClassification, type CustomerListItem, type CustomerWriteBody, type SavedCustomer } from "../api/customers";
import type { RoutingDecision } from "../api/membershipRouting";
import type { DeviceSession } from "../types/setup";
import { normalizeDigits, normalizeLoose, normalizeStrict } from "./arabicSearch";
import { isOnline, reportUnreachable } from "./connection";
import { requireOnline } from "./onlineRequired";
import { enqueue, type OutboxEntry, type SendResult } from "./outbox";
import { uploadGrantHeaders } from "./backgroundUpload";
import { offlineStore } from "./store";

/**
 * الزبائن على الحاسوب التابع دون اتصال (المرحلة 3، 21 ديسمبر 2026):
 * البحث والاختيار من نسخة محفوظة، وتسجيل زبون جديد يُحفظ في الطابور ويصل للمركز «غير محقق»
 * (قرار المالك: رمز التحقق لا يُرسل دون اتصال). الرصيد والنقاط والاستدانة تحتاج المركز.
 */
export const CUSTOMER_KIND = "customer";
export const MEMBERSHIP_EXCEPTION_KIND = "customer-membership-exception";
export const OFFLINE_CUSTOMER_SAVED = "حُفظ الزبون على هذا الجهاز دون اتصال، وسيُرسل للمركز «غير محقق» عند عودة الاتصال.";

export interface OfflineSpecialPrice {
  customerItemSpecialPriceId: string;
  itemId: string;
  specialPrice: number;
  minimumQuantity: number;
  bundlePrice: number;
}

export interface OfflineCustomer {
  customerId: string;
  customerNumber: string | null;
  name: string;
  nameStrict: string;
  nameLoose: string;
  phone: string | null;
  normalizedPhone: string | null;
  secondaryNormalizedPhone: string | null;
  customerClassificationId: string | null;
  classificationName: string | null;
  priceTypeId: string | null;
  priceCode: string | null;
  variableValueDiscountPercent: number | null;
  isActive: boolean;
  notes: string | null;
  whatsAppPhoneE164: string | null;
  phoneVerificationStatus: string | null;
  specialPrices: OfflineSpecialPrice[];
  /** سُجّل على هذا الجهاز دون اتصال ولم يصل للمركز بعد. */
  pendingUpload?: boolean;
}

export interface OfflineCustomerPage {
  customers: OfflineCustomer[];
  next: string | null;
  mayRequireVerification: boolean;
}

export type CustomerPageLoader = (after: string | null) => Promise<OfflineCustomerPage>;

export function customerPageLoader(session: DeviceSession): CustomerPageLoader {
  return async (after) => {
    const params = new URLSearchParams({ take: "1000" });
    if (after) params.set("after", after);
    const response = await fetch(`/api/customers/offline-snapshot?${params}`, {
      credentials: "include",
      headers: { ...deviceHeaders(session), "X-XtraPOS-Background": "1" },
    });
    if (!response.ok) throw new Error(`customers snapshot ${response.status}`);
    return (await response.json()) as OfflineCustomerPage;
  };
}

const MAY_VERIFY = "customers:mayRequireVerification";
const LISTS = "customers:lists";

/** ينزّل كل الزبائن، ويستبدل المحفوظ في النهاية فقط. الزبائن المسجّلون دون اتصال ولم يصلوا بعد يبقون. */
export async function syncCustomers(load: CustomerPageLoader, now = () => new Date()): Promise<{ syncedAt: string; count: number }> {
  const downloaded: OfflineCustomer[] = [];
  let mayVerify = false;
  let after: string | null = null;
  for (let guard = 0; guard < 10_000; guard += 1) {
    const page: OfflineCustomerPage = await load(after);
    downloaded.push(...page.customers);
    mayVerify = mayVerify || page.mayRequireVerification;
    if (!page.next || page.customers.length === 0) break;
    after = page.next;
  }
  const store = offlineStore();
  const keep = new Set(downloaded.map((customer) => customer.customerId));
  for (const saved of await store.all<OfflineCustomer>("customers")) {
    if (saved.pendingUpload && !keep.has(saved.customerId)) keep.add(saved.customerId);
  }
  const stale = (await store.keys("customers")).filter((key) => !keep.has(key));
  await store.putMany("customers", downloaded.map((customer) => [customer.customerId, customer] as const));
  for (const key of stale) await store.delete("customers", key);
  await store.put("meta", MAY_VERIFY, mayVerify);
  const mark = { syncedAt: now().toISOString(), count: downloaded.length };
  await store.put("meta", "sync:customers", mark);
  return mark;
}

export async function offlineCustomer(customerId: string): Promise<OfflineCustomer | undefined> {
  return offlineStore().get<OfflineCustomer>("customers", customerId);
}

function normalizePhone(value: string): string {
  return normalizeDigits(value).replace(/[\s\-()\u2010\u2011\u2013\u2014]/g, "");
}

/** بحث الزبائن في المحفوظ بترتيب بحث المركز: الرقم، الهاتف، الاسم المطابق، ثم ما يبدأ به، ثم ما يحتويه. */
export function searchCustomers(customers: OfflineCustomer[], search: string): OfflineCustomer[] {
  const text = search.trim();
  if (!text) return customers.filter((customer) => customer.isActive).sort((a, b) => a.name.localeCompare(b.name, "ar"));
  const lower = text.toLocaleLowerCase();
  const phone = normalizePhone(text);
  const strict = normalizeStrict(text).toLocaleLowerCase();
  const loose = normalizeLoose(text).toLocaleLowerCase();
  const rank = (customer: OfflineCustomer): number | null => {
    const number = (customer.customerNumber ?? "").toLocaleLowerCase();
    const name = customer.nameStrict.toLocaleLowerCase();
    if (number && (number === lower || number === normalizeDigits(text))) return 0;
    if (phone && (customer.normalizedPhone === phone || customer.secondaryNormalizedPhone === phone)) return 1;
    if (customer.name.toLocaleLowerCase() === lower) return 2;
    if (strict && name === strict) return 3;
    if (strict && name.startsWith(strict)) return 4;
    if (strict && name.includes(strict)) return 5;
    if (loose && customer.nameLoose.toLocaleLowerCase().includes(loose)) return 6;
    if (number.includes(lower) || (customer.phone ?? "").includes(text)) return 6;
    return null;
  };
  return customers
    .map((customer) => ({ customer, rank: rank(customer) }))
    .filter((entry): entry is { customer: OfflineCustomer; rank: number } => entry.rank !== null)
    .sort((a, b) => a.rank - b.rank || a.customer.name.localeCompare(b.customer.name, "ar"))
    .map((entry) => entry.customer);
}

export function listItem(customer: OfflineCustomer): CustomerListItem {
  return {
    customerId: customer.customerId,
    customerNumber: customer.customerNumber,
    name: customer.name,
    phone: customer.phone,
    classificationName: customer.classificationName,
    priceCode: customer.priceCode,
    variableValueDiscountPercent: customer.variableValueDiscountPercent == null ? "" : String(customer.variableValueDiscountPercent),
    customerClassificationId: customer.customerClassificationId,
    priceTypeId: customer.priceTypeId,
    notes: customer.notes,
    rowVersion: null,
    whatsAppPhoneE164: customer.whatsAppPhoneE164,
    phoneVerificationStatus: customer.phoneVerificationStatus,
  };
}

/* ---------- «توجيه التحقق» دون اتصال ---------- */

const routingKey = (customerId: string) => `routing:${customerId}`;

/** آخر قرار تحقق معروف لهذا الزبون (يُحفظ كلما سُئل المركز). */
export async function rememberRouting(customerId: string, decision: RoutingDecision): Promise<void> {
  await offlineStore().put("meta", routingKey(customerId), { action: decision.action, required: decision.required });
}

/**
 * قرار المالك (21 ديسمبر 2026): زبون يُطلب منه التحقق عادةً يُسعَّر دون اتصال بالمستوى الأدنى (كما لو رفض التحقق).
 * قراره معروف ⇒ يُتبع؛ غير معروف ⇒ المستوى الأدنى ما دامت قواعد التحقق فعالة.
 */
export async function needsStepDownOffline(customerId: string): Promise<boolean> {
  const store = offlineStore();
  const known = await store.get<{ action: string; required: boolean }>("meta", routingKey(customerId));
  if (known) return known.action !== "None" && known.required;
  return Boolean(await store.get<boolean>("meta", MAY_VERIFY));
}

type RoutingClient = { decide(customerId: string): Promise<RoutingDecision> } & Record<string, unknown>;

/** قرار التحقق: من المركز (ويُحفظ)؛ ودون اتصال لا نافذة تحقق، والتسعير يتولى المستوى الأدنى. */
export function offlineRoutingClient<T extends RoutingClient>(session: DeviceSession, base: T): T {
  if (!session.follower) return base;
  return {
    ...base,
    async decide(customerId: string) {
      if (isOnline()) {
        try {
          const decision = await base.decide(customerId);
          await rememberRouting(customerId, decision).catch(() => undefined);
          return decision;
        } catch (error) {
          if (!(error instanceof TypeError) && isOnline()) throw error;
          reportUnreachable();
        }
      }
      return { action: "None", required: false, ruleName: null, hasMembership: null, continueWithDiscount: true } satisfies RoutingDecision;
    },
  } as T;
}

/* ---------- عميل الزبائن ---------- */

type CustomerClient = ReturnType<typeof createCustomerClient>;

async function savedLists(): Promise<{ classifications: CustomerClassification[]; priceTypes: { priceTypeId: string; priceCode: string; priceName: string }[]; callingCodes: { code: string; name: string }[] }> {
  return (await offlineStore().get("meta", LISTS)) ?? { classifications: [], priceTypes: [], callingCodes: [] };
}

/** التصنيفات وأنواع الأسعار مع نسخة الزبائن (طلب خلفي): لخصم الوزن دون اتصال، ولشاشة زبون جديد وإن لم تُفتح من قبل. */
export async function syncCustomerLists(session: DeviceSession): Promise<void> {
  const load = async (path: string) => {
    const response = await fetch(path, { credentials: "include", headers: { ...deviceHeaders(session), "X-XtraPOS-Background": "1" } });
    if (!response.ok) throw new Error(`customer lists ${response.status}`);
    return response.json();
  };
  const { classifications } = (await load("/api/customers/classifications")) as { classifications?: Record<string, unknown>[] };
  if (Array.isArray(classifications)) {
    await rememberList("classifications", classifications.map(mapClassification).filter((row) => row.customerClassificationId && row.name));
  }
  const priceTypes = (await load("/api/customers/price-types")) as unknown;
  if (Array.isArray(priceTypes)) await rememberList("priceTypes", priceTypes);
}

/** أقل نسبة خصم وزن بين التصنيفات المحفوظة التي سعرها هذا المستوى، أو null إن لم يُحفظ تصنيف له. */
export async function classificationScaleDiscount(priceCode: string): Promise<number | null> {
  const { classifications, priceTypes } = await savedLists();
  const code = priceCode.toLocaleLowerCase();
  const types = new Set(priceTypes
    .filter((type) => [code, `${code}price`].includes(type.priceCode.toLocaleLowerCase()))
    .map((type) => type.priceTypeId));
  const discounts = classifications
    .filter((entry) => entry.defaultPriceTypeId && types.has(entry.defaultPriceTypeId))
    .map((entry) => entry.defaultVariableValueDiscountPercent)
    .filter((discount): discount is number => typeof discount === "number");
  return discounts.length ? Math.min(...discounts) : null;
}

async function rememberList(key: "classifications" | "priceTypes" | "callingCodes", value: unknown[]) {
  const lists = await savedLists();
  await offlineStore().put("meta", LISTS, { ...lists, [key]: value });
}

/** نداء للمركز، وعند الانقطاع (أو العمل دون اتصال) البديل المحفوظ. */
async function orSaved<T>(session: DeviceSession, online: () => Promise<T>, saved: () => Promise<T>): Promise<T> {
  if (!session.follower || isOnline()) {
    try {
      return await online();
    } catch (error) {
      if (!session.follower || (!(error instanceof TypeError) && isOnline())) throw error;
      reportUnreachable();
    }
  }
  return saved();
}

function needsConnection(reason: string): never {
  requireOnline(reason);
  throw new SetupClientError(reason);
}

/** عميل الزبائن للحاسوب التابع: من المركز، ومن المحفوظ دون اتصال. غيره كما هو. */
export function customerClientFor(session: DeviceSession): CustomerClient {
  const base = createCustomerClient(session);
  if (!session.follower) return base;
  return {
    ...base,
    search: (search, page = 1) => orSaved(session, () => base.search(search, page), async () => {
      const found = searchCustomers(await offlineStore().all<OfflineCustomer>("customers"), search);
      const size = 50;
      return { customers: found.slice((page - 1) * size, page * size).map(listItem), totalCount: found.length, syncState: "Offline" };
    }),
    get: (customerId) => orSaved(session, () => base.get(customerId), async () => {
      const found = await offlineCustomer(customerId);
      return found ? listItem(found) : null;
    }),
    classifications: () => orSaved(session, async () => {
      const value = await base.classifications();
      await rememberList("classifications", value).catch(() => undefined);
      return value;
    }, async () => (await savedLists()).classifications),
    priceTypes: () => orSaved(session, async () => {
      const value = await base.priceTypes();
      await rememberList("priceTypes", value).catch(() => undefined);
      return value;
    }, async () => (await savedLists()).priceTypes),
    callingCodes: () => orSaved(session, async () => {
      const value = await base.callingCodes();
      await rememberList("callingCodes", value).catch(() => undefined);
      return value;
    }, async () => (await savedLists()).callingCodes),
    saveCustomer: (body, customerId) => orSaved(session, () => base.saveCustomer(body, customerId), async () => {
      if (customerId) needsConnection("تعديل بيانات زبون يحتاج اتصالاً بالمركز. يمكنك تسجيل زبون جديد دون اتصال.");
      return saveCustomerOffline(body);
    }),
    sendRegistration: (...args) => orSaved(session, () => base.sendRegistration(...args), async () =>
      needsConnection("إرسال رمز التحقق يحتاج اتصالاً. احفظ الزبون دون تحقق، ويُتحقق من هاتفه لاحقاً.")),
    creditPolicy: (...args) => orSaved(session, () => base.creditPolicy(...args), async () =>
      needsConnection("الاستدانة ورصيد الزبون تحتاج اتصالاً بالمركز.")),
    specialPrices: (customerId) => orSaved(session, () => base.specialPrices(customerId), async () => {
      const found = await offlineCustomer(customerId);
      return (found?.specialPrices ?? []).map((price) => ({
        customerItemSpecialPriceId: price.customerItemSpecialPriceId, itemId: price.itemId, itemNumber: "", itemName: "",
        basePrice: 0, specialPrice: price.specialPrice, minimumQuantity: price.minimumQuantity, bundlePrice: price.bundlePrice,
        validFrom: null, validTo: null, isActive: true, rowVersion: "",
      }));
    }),
  };
}

export interface OfflineCustomerPayload {
  customerId: string;
  body: CustomerWriteBody;
}

/** زبون جديد دون اتصال: معرّف من الجهاز، يظهر فوراً في البحث والبيع، ويُرسل بالترتيب. */
export async function saveCustomerOffline(body: CustomerWriteBody, userId = "", now = new Date()): Promise<SavedCustomer> {
  if (!body.customerNumber?.trim() || !body.name?.trim()) throw new SetupClientError("رقم الزبون واسمه مطلوبان.");
  const store = offlineStore();
  const all = await store.all<OfflineCustomer>("customers");
  if (all.some((customer) => customer.customerNumber === body.customerNumber.trim())) throw new SetupClientError("رقم الزبون مستخدم بالفعل.");
  const lists = await savedLists();
  const priceType = lists.priceTypes.find((type) => type.priceTypeId === body.priceTypeId);
  const classification = lists.classifications.find((item) => item.customerClassificationId === body.customerClassificationId);
  const customerId = crypto.randomUUID();
  const phone = body.phone?.trim() || null;
  const customer: OfflineCustomer = {
    customerId,
    customerNumber: body.customerNumber.trim(),
    name: body.name.trim(),
    nameStrict: normalizeStrict(body.name),
    nameLoose: normalizeLoose(body.name),
    phone,
    normalizedPhone: phone ? normalizePhone(phone) : null,
    secondaryNormalizedPhone: null,
    customerClassificationId: body.customerClassificationId || null,
    classificationName: classification?.name ?? null,
    priceTypeId: body.priceTypeId || null,
    priceCode: priceType?.priceCode ?? null,
    variableValueDiscountPercent: body.variableValueDiscountPercent ?? null,
    isActive: true,
    notes: body.notes ?? null,
    whatsAppPhoneE164: null,
    phoneVerificationStatus: "Unverified",
    specialPrices: [],
    pendingUpload: true,
  };
  await store.put("customers", customerId, customer);
  // رمز التحقق ومفتاح العضوية لا يُرسلان دون اتصال: يُحفظ «غير محقق».
  const sent: CustomerWriteBody = { ...body, verificationId: undefined, passkeySessionId: undefined, membershipAttemptId: undefined };
  await enqueue<OfflineCustomerPayload>(CUSTOMER_KIND, { customerId, body: sent }, userId, `customer:${customerId}`, now);
  return {
    customerId,
    customerNumber: customer.customerNumber,
    name: customer.name,
    rowVersion: "",
    phoneVerificationStatus: "Unverified",
    whatsAppPhoneE164: null,
    priceCode: customer.priceCode,
    priceTypeId: customer.priceTypeId,
    classificationName: customer.classificationName,
    customerClassificationId: customer.customerClassificationId,
    notes: customer.notes,
    variableValueDiscountPercent: customer.variableValueDiscountPercent,
    offline: true,
  };
}

/** «تخطي العضوية» لزبون سُجّل دون اتصال: يُرسل بعد الزبون نفسه. */
export async function queueMembershipException(customerId: string, userId = ""): Promise<void> {
  await enqueue(MEMBERSHIP_EXCEPTION_KIND, { customerId }, userId, `membership-exception:${customerId}`);
}

async function failure(response: Response, fallback: string): Promise<SendResult> {
  const body = (await response.json().catch(() => ({}))) as { message?: string };
  if (response.status === 401) return { outcome: "retry", reason: "سجّل الدخول متصلاً لإرسال البيانات المحفوظة." };
  if (response.status >= 500 || response.status === 408 || response.status === 429) return { outcome: "retry", reason: body.message || "المركز غير متاح الآن." };
  return { outcome: "rejected", reason: body.message || fallback };
}

export function customerSender(session: DeviceSession) {
  return async (entry: OutboxEntry): Promise<SendResult> => {
    const payload = entry.payload as OfflineCustomerPayload;
    const response = await fetch("/api/customers", {
      method: "POST",
      credentials: "include",
      headers: { "Content-Type": "application/json", ...deviceHeaders(session), "X-XtraPOS-Background": "1", ...(await uploadGrantHeaders()) },
      body: JSON.stringify({ ...payload.body, offlineCustomerId: payload.customerId }),
    });
    if (!response.ok) return failure(response, `رفض المركز الزبون (${response.status}).`);
    const store = offlineStore();
    const saved = await store.get<OfflineCustomer>("customers", payload.customerId);
    if (saved) await store.put("customers", payload.customerId, { ...saved, pendingUpload: false });
    return { outcome: "sent" };
  };
}

export function membershipExceptionSender(session: DeviceSession) {
  return async (entry: OutboxEntry): Promise<SendResult> => {
    const { customerId } = entry.payload as { customerId: string };
    const response = await fetch(`/api/customers/${encodeURIComponent(customerId)}/membership/exception`, {
      method: "POST",
      credentials: "include",
      headers: { ...deviceHeaders(session), "X-XtraPOS-Background": "1", ...(await uploadGrantHeaders()) },
    });
    return response.ok ? { outcome: "sent" } : failure(response, "تعذر تسجيل تخطي العضوية.");
  };
}
