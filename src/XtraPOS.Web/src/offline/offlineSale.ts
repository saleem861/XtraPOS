import { checkoutBody, CheckoutClientError, NETWORK_FAILURE, type CheckoutPayment, type CompletedSale } from "../api/checkout";
import { deviceHeaders } from "../api/client";
import { PricingClientError } from "../api/pricing";
import { addDecimals, compareDecimals, divideAsServer, isPositiveDecimal, multiplyAsServer, roundScaleValue, subtractDecimals } from "../cart/decimal";
import { cartTotals, type CartDraft, type FixedQuote, type VariableQuote } from "../cart/model";
import type { ItemCatalogClient, ItemListItem, ItemPage, ItemQuery } from "../catalog/types";
import type { DeviceSession } from "../types/setup";
import { normalizeDigits, normalizeLoose, normalizeStrict } from "./arabicSearch";
import { isOnline, reportUnreachable } from "./connection";
import { requireOnline } from "./onlineRequired";
import { enqueue, flushOutbox, pendingEntries, type OutboxEntry, type SendResult } from "./outbox";
import { offlineItems, type OfflineItem } from "./snapshot";
import { classificationScaleDiscount, needsStepDownOffline, offlineCustomer, type OfflineCustomer } from "./offlineCustomers";
import { uploadGrantHeaders } from "./backgroundUpload";
import { offlineStore } from "./store";

/**
 * البيع دون اتصال على الجهاز التابع (21 ديسمبر 2026): بيع نقدي (أو بطاقة) لزبون عام أو محفوظ،
 * بالأصناف ثابتة السعر وأصناف الميزان، من النسخة المحفوظة. الفاتورة تُحفظ في الطابور وتُرسل للمركز بالترتيب
 * حين يعود الاتصال. ما يحتاج المركز (الآجل، زبون غير محفوظ) يُرفض بنافذة «تحتاج اتصالاً».
 */
export const SALE_KIND = "sale";
export const DEFAULT_PRICE_CODE = "Price0";
export const OFFLINE_SAVED_MESSAGE = "تم البيع دون اتصال: حُفظت الفاتورة على هذا الجهاز، وستُرسل للمركز تلقائياً عند عودة الاتصال.";

const CUSTOMER_MISSING_REASON = "هذا الزبون غير محفوظ على هذا الجهاز بعد. اتصل بالإنترنت ليحدّث البرنامج الزبائن، أو بِع لزبون عام.";
const PAYMENT_REASON = "دون اتصال يُقبل الدفع نقداً أو بالبطاقة فقط.";
const NO_ITEMS_REASON = "لا توجد نسخة محفوظة من الأصناف على هذا الجهاز بعد. اتصل بالإنترنت مرة واحدة ليحفظ البرنامج الأصناف، ثم يمكنك البيع دون اتصال.";

/** هل يعمل هذا الجهاز الآن من المحفوظ: جهاز تابع، والمركز غير متاح. */
export function workingOffline(session: DeviceSession): boolean {
  return Boolean(session.follower) && !isOnline();
}

/** انقطاع الطلب نفسه (لا رد من الخادم)، لا رفض منه. */
export function isConnectionFailure(error: unknown): boolean {
  return error instanceof TypeError || (error instanceof CheckoutClientError && error.code === NETWORK_FAILURE);
}

function priceOf(item: OfflineItem, code = DEFAULT_PRICE_CODE) {
  // «DealerPrice» و«Dealer» نفس المستوى (كما في PricingStepDown.LowerTypeAsync).
  return item.prices?.find((price) => price.priceCode === code)
    ?? item.prices?.find((price) => price.priceCode === `${code}Price`)
    ?? null;
}

/** «توجيه التحقق»: المستوى الأدنى بدرجة (منقول من PricingStepDown في الخادم). */
const LOWER: Record<string, string> = {
  dealer: "MajorCustomer",
  majorcustomer: "Price1",
  price1: "Price2",
  price2: "Price3",
  price3: DEFAULT_PRICE_CODE,
  specialcustomer: DEFAULT_PRICE_CODE,
};

export function normalizePriceCode(code: string | null | undefined): string {
  let value = (code ?? "").trim();
  if (value.length > 5 && value.toLocaleLowerCase().endsWith("price")) value = value.slice(0, -5);
  return value || DEFAULT_PRICE_CODE;
}

export function lowerPriceCode(code: string | null | undefined): string {
  const normal = normalizePriceCode(code);
  if (normal.toLocaleLowerCase() === DEFAULT_PRICE_CODE.toLocaleLowerCase()) return DEFAULT_PRICE_CODE;
  return LOWER[normal.toLocaleLowerCase()] ?? DEFAULT_PRICE_CODE;
}

/** بحث الأصناف في النسخة المحفوظة بترتيب بحث الخادم: الرقم، ثم الاسم المطابق، ثم ما يبدأ به، ثم ما يحتويه. */
export function searchItems(items: OfflineItem[], query: ItemQuery): ItemPage {
  const text = query.search.trim();
  const lower = text.toLocaleLowerCase();
  const digits = normalizeDigits(text).toLocaleLowerCase();
  const strict = normalizeStrict(text).toLocaleLowerCase();
  const loose = normalizeLoose(text).toLocaleLowerCase();
  const active = items.filter((item) =>
    query.activity === "all" ? true : query.activity === "inactive" ? !item.isActive : item.isActive);
  const number = (item: OfflineItem) => item.itemNumber.toLocaleLowerCase();
  const rank = (item: OfflineItem): number | null => {
    if (!text) return 6;
    const itemStrict = item.nameStrict.toLocaleLowerCase();
    const itemLoose = item.nameLoose.toLocaleLowerCase();
    if (number(item) === lower || number(item) === digits) return 0;
    if (query.exact) return null;
    if (item.itemName.toLocaleLowerCase() === lower) return 1;
    if (strict && itemStrict === strict) return 2;
    if (strict && itemStrict.startsWith(strict)) return 3;
    if (strict && itemStrict.includes(strict)) return 4;
    if (loose && (itemLoose === loose || itemLoose.startsWith(loose))) return 5;
    if (number(item).includes(lower) || (digits && number(item).includes(digits))) return 6;
    if (loose && itemLoose.includes(loose)) return 6;
    return null;
  };
  const matched = active
    .map((item) => ({ item, rank: rank(item) }))
    .filter((entry): entry is { item: OfflineItem; rank: number } => entry.rank !== null)
    .sort((a, b) => a.rank - b.rank
      || (query.sort === "name" ? a.item.itemName.localeCompare(b.item.itemName, "ar") : 0)
      || a.item.itemNumber.localeCompare(b.item.itemNumber));
  const page = Math.max(1, query.page);
  const slice = matched.slice((page - 1) * query.pageSize, page * query.pageSize);
  return {
    items: slice.map(({ item }): ItemListItem => ({
      itemId: item.itemId,
      itemNumber: item.itemNumber,
      itemName: item.itemName,
      itemType: item.itemType,
      classification: item.classification,
      isActive: item.isActive,
      isProhibited: item.isProhibited,
      resolvedPrice: query.resolvePrice ? Number(priceOf(item)?.price ?? NaN) || null : null,
    })),
    totalCount: matched.length,
    page,
    pageSize: query.pageSize,
  };
}

/**
 * تسعير صنف من النسخة المحفوظة كما يسعّره المركز (PricingResolver): بلا زبون السعر العادي؛ للزبون نوع سعره،
 * وسعره الاستثنائي إن بلغت الكمية حدّه الأدنى؛ وبالمستوى الأدنى بدرجة بلا أسعار استثنائية إن رفض التحقق (stepDown).
 */
export function offlineQuote(
  item: OfflineItem | undefined,
  customer: OfflineCustomer | null,
  options: { quantity?: string; applySpecial?: boolean; stepDown?: boolean; now?: Date } = {},
): FixedQuote {
  if (!item) throw new PricingClientError("الصنف غير موجود في الأصناف المحفوظة على هذا الجهاز.");
  if (!item.isActive || item.isProhibited) throw new PricingClientError("الصنف غير متاح للبيع.");
  if (customer && !customer.isActive) throw new PricingClientError("الزبون غير فعال.");
  const standard = priceOf(item);
  let tier = standard;
  if (customer) {
    const code = options.stepDown ? lowerPriceCode(customer.priceCode) : normalizePriceCode(customer.priceCode);
    tier = (!options.stepDown && customer.priceTypeId ? item.prices?.find((price) => price.priceTypeId === customer.priceTypeId) : undefined)
      ?? priceOf(item, code)
      ?? (options.stepDown ? standard : null);
  }
  if (!tier) throw new PricingClientError("لا يوجد سعر لهذا النوع.");
  const quantity = Math.abs(Number(options.quantity ?? "1")) || 1;
  const special = customer && options.applySpecial !== false && !options.stepDown
    ? customer.specialPrices.find((price) => price.itemId === item.itemId)
    : undefined;
  const useSpecial = Boolean(special && special.minimumQuantity > 0 && quantity >= special.minimumQuantity);
  return {
    itemId: item.itemId,
    itemNumber: item.itemNumber,
    itemName: item.itemName,
    priceTypeId: tier.priceTypeId,
    priceTypeCode: tier.priceCode,
    basePrice: String(standard?.price ?? tier.price),
    unitPrice: String(useSpecial ? special!.specialPrice : tier.price),
    priceSource: useSpecial ? "CustomerItemSpecial" : tier.priceSource,
    pricingResolvedAt: (options.now ?? new Date()).toISOString(),
  };
}

/** صنف سعر كيلو الميزان (VariableValuePricing.ReferenceItemNumber في الخادم). */
export const SCALE_ITEM_NUMBER = "1300";

/** نِسب خصم الوزن المعروفة لكل مستوى (PricingStepDown.DefaultDiscounts) حين لا تصنيف محفوظ لذلك المستوى. */
const SCALE_DISCOUNT: Record<string, number> = {
  dealer: 31.8182,
  majorcustomer: 26.2626,
  price1: 22,
  price2: 18,
  price3: 12,
  specialcustomer: 10,
};

/** صاحب المخزون ومعامل التحويل: سلسلة الوحدات من الصنف إلى وحدته الأصغر (StockOwnership.Resolve). */
function stockOwner(items: OfflineItem[], item: OfflineItem): { owner: OfflineItem; factor: string } {
  const seen = new Set<string>();
  let owner = item;
  let factor = "1";
  while (!seen.has(owner.itemId)) {
    seen.add(owner.itemId);
    const number = owner.itemNumber;
    const link = owner.units.find((unit) => unit.internalUnitItemNumber && unit.internalUnitItemNumber !== number && unit.unitsPerPackage > 0);
    const next = link && items.find((candidate) => candidate.itemNumber === link.internalUnitItemNumber);
    if (!link || !next) return { owner, factor };
    factor = multiplyAsServer(factor, String(link.unitsPerPackage));
    owner = next;
  }
  throw new PricingClientError("وحدات صنف الميزان غير صالحة.");
}

/**
 * تسعير الميزان من المحفوظ كما يسعّره المركز (VariableValuePricingResolver): الوزن = القيمة ÷ سعر الكيلو،
 * والسعر = القيمة بعد خصم الوزن للزبون ثم التقريب. stepDownDiscount: نسبة المستوى الأدنى إن وجب النزول.
 */
export function offlineScaleQuote(
  items: OfflineItem[],
  enteredScaleValue: string,
  customer: OfflineCustomer | null,
  options: { stepDownDiscount?: number | null; referenceItemName?: string; branchId?: string; now?: Date } = {},
): VariableQuote {
  if (!isPositiveDecimal(enteredScaleValue)) throw new PricingClientError("قيمة الميزان غير صالحة.");
  const reference = items.find((item) => item.itemNumber === SCALE_ITEM_NUMBER);
  if (!reference) throw new PricingClientError("صنف القيمة المتغيرة غير موجود.");
  if (!reference.isActive || reference.isProhibited) throw new PricingClientError("صنف القيمة المتغيرة غير متاح للبيع.");
  if (customer && !customer.isActive) throw new PricingClientError("الزبون غير فعال.");
  const price = priceOf(reference);
  if (!price) throw new PricingClientError("لا يوجد سعر كيلو مرجعي.");
  if (price.price <= 0) throw new PricingClientError("سعر الكيلو المرجعي غير صالح.");
  let discount = customer?.variableValueDiscountPercent ?? 0;
  if (customer && options.stepDownDiscount != null) discount = Math.min(Math.max(0, discount), options.stepDownDiscount);

  const { owner, factor } = stockOwner(items, reference);
  const weightKg = divideAsServer(enteredScaleValue, String(price.price));
  const raw = multiplyAsServer(enteredScaleValue, subtractDecimals("1", divideAsServer(String(discount), "100")));
  return {
    referenceItemId: reference.itemId,
    referenceItemNumber: reference.itemNumber,
    referenceItemName: options.referenceItemName || reference.itemName,
    stockOwnerItemId: owner.itemId,
    stockOwnerItemNumber: owner.itemNumber,
    enteredScaleValue,
    referenceBasePrice: String(price.price),
    referencePriceSource: price.priceSource,
    weightKg,
    weightGrams: multiplyAsServer(weightKg, "1000"),
    stockOwnerConversionFactor: factor,
    projectedStockOwnerQuantity: multiplyAsServer(weightKg, factor),
    variableValueDiscountPercent: String(discount),
    rawDiscountedValue: raw,
    finalSellingPrice: roundScaleValue(raw),
    roundingPolicy: "LegacyVariableValueV1",
    projectedCost: null,
    costSource: "Unavailable",
    branchId: options.branchId ?? "",
    pricingResolvedAt: (options.now ?? new Date()).toISOString(),
  };
}

/** نسبة خصم الوزن للمستوى الأدنى بدرجة (PricingStepDown.LowerDiscountAsync). */
async function stepDownScaleDiscount(customer: OfflineCustomer): Promise<number> {
  const lower = lowerPriceCode(customer.priceCode);
  if (lower === DEFAULT_PRICE_CODE) return 0;
  return (await classificationScaleDiscount(lower)) ?? SCALE_DISCOUNT[lower.toLocaleLowerCase()] ?? 0;
}

/** الزبون المحفوظ وهل يُسعَّر بالمستوى الأدنى. قرار المالك: من يُطلب منه التحقق عادةً يُسعَّر دون اتصال بالمستوى الأدنى. */
async function savedCustomer(customerId: string | null, stepDown?: boolean | number): Promise<{ customer: OfflineCustomer | null; down: boolean }> {
  if (!customerId) return { customer: null, down: Boolean(stepDown) };
  const customer = await offlineCustomer(customerId);
  if (!customer) {
    requireOnline(CUSTOMER_MISSING_REASON);
    throw new PricingClientError(CUSTOMER_MISSING_REASON);
  }
  return { customer, down: Boolean(stepDown) || await needsStepDownOffline(customerId) };
}

async function savedItems(): Promise<OfflineItem[]> {
  const items = await offlineItems();
  if (items.length === 0) {
    requireOnline(NO_ITEMS_REASON);
    throw new PricingClientError(NO_ITEMS_REASON);
  }
  return items;
}

/** عميل الأصناف: من المركز، ومن المحفوظ حين يعمل الجهاز التابع دون اتصال أو ينقطع الطلب. */
export function offlineItemClient(session: DeviceSession, base: ItemCatalogClient): ItemCatalogClient {
  if (!session.follower) return base;
  return {
    ...base,
    async loadItems(query) {
      if (!workingOffline(session)) {
        try {
          return await base.loadItems(query);
        } catch (error) {
          if (!(error instanceof TypeError) && isOnline()) throw error;
          reportUnreachable();
        }
      }
      return searchItems(await savedItems(), query);
    },
  };
}

type PricingClient = {
  resolveFixed(itemId: string, customerId: string | null, itemNumber: string, itemName: string, quantity?: string, applySpecial?: boolean, stepDown?: boolean | number): Promise<FixedQuote>;
  resolveVariable(enteredScaleValue: string, customerId: string | null, referenceItemName: string, stepDown?: boolean | number): Promise<VariableQuote>;
};

/** عميل التسعير: من المركز، ومن المحفوظ دون اتصال (الأصناف ثابتة السعر وأصناف الميزان). */
export function offlinePricingClient<T extends PricingClient>(session: DeviceSession, base: T): T {
  if (!session.follower) return base;
  return {
    ...base,
    async resolveFixed(itemId: string, customerId: string | null, itemNumber: string, itemName: string, quantity?: string, applySpecial?: boolean, stepDown?: boolean | number) {
      if (!workingOffline(session)) {
        try {
          return await base.resolveFixed(itemId, customerId, itemNumber, itemName, quantity, applySpecial, stepDown);
        } catch (error) {
          if (!(error instanceof TypeError) && isOnline()) throw error;
          reportUnreachable();
        }
      }
      const items = await savedItems();
      const { customer, down } = await savedCustomer(customerId, stepDown);
      return offlineQuote(items.find((item) => item.itemId === itemId), customer, { quantity, applySpecial, stepDown: down });
    },
    async resolveVariable(enteredScaleValue: string, customerId: string | null, referenceItemName: string, stepDown?: boolean | number) {
      if (!workingOffline(session)) {
        try {
          return await base.resolveVariable(enteredScaleValue, customerId, referenceItemName, stepDown);
        } catch (error) {
          if (!(error instanceof TypeError) && isOnline()) throw error;
          reportUnreachable();
        }
      }
      const items = await savedItems();
      const { customer, down } = await savedCustomer(customerId, stepDown);
      return offlineScaleQuote(items, enteredScaleValue, customer, {
        stepDownDiscount: customer && down ? await stepDownScaleDiscount(customer) : null,
        referenceItemName,
        branchId: session.branchId,
      });
    },
  } as T;
}

/* ---------- أرقام الفواتير دون اتصال ---------- */

const numberKey = (deviceId: string) => `saleNumber:${deviceId}`;

/** الرقم التالي المعروف لفواتير هذه النقطة (من المركز أو من آخر فاتورة). لا يرجع للخلف. */
export async function rememberNextSaleNumber(deviceId: string, next: number | null | undefined): Promise<void> {
  if (!next || !Number.isFinite(next)) return;
  const store = offlineStore();
  const current = (await store.get<number>("meta", numberKey(deviceId))) ?? 0;
  if (next > current) await store.put("meta", numberKey(deviceId), next);
}

/** يأخذ رقم الفاتورة التالي لبيع دون اتصال (null إن لم يُعرف بعد). */
export async function takeOfflineSaleNumber(deviceId: string): Promise<number | null> {
  const store = offlineStore();
  const next = await store.get<number>("meta", numberKey(deviceId));
  if (!next) return null;
  await store.put("meta", numberKey(deviceId), next + 1);
  return next;
}

export async function loadNextSaleNumber(session: DeviceSession): Promise<void> {
  const response = await fetch("/api/pos/checkout/offline-next-number", {
    credentials: "include",
    headers: { ...deviceHeaders(session), "X-XtraPOS-Background": "1" },
  });
  if (!response.ok) return;
  const body = (await response.json()) as { next?: number | null };
  await rememberNextSaleNumber(session.deviceId, body.next ?? null);
}

/* ---------- البيع ---------- */

export interface OfflineSalePayload {
  cartId: string;
  body: string;
  saleNumber: number | null;
  total: string;
  soldAt: string;
}

/** فاتورة دون اتصال: يتحقق أنها مما يُباع دون اتصال، ويحسب الباقي كما يحسبه المركز. */
export function offlineCompletedSale(cart: CartDraft, payments: CheckoutPayment[], saleNumber: number | null): CompletedSale {
  if (payments.some((payment) => payment.method !== "Cash" && payment.method !== "Card")) {
    requireOnline(PAYMENT_REASON);
    throw new CheckoutClientError(PAYMENT_REASON, "OFFLINE_PAYMENT");
  }
  const total = cartTotals(cart).total;
  const paid = payments.reduce((sum, payment) => addDecimals(sum, payment.amount), "0");
  if (compareDecimals(paid, total) !== 0) {
    throw new CheckoutClientError("مجموع الدفعات لا يساوي إجمالي الفاتورة.", "PAYMENT_TOTAL_MISMATCH");
  }
  return {
    saleId: cart.cartId,
    saleNumber: saleNumber ?? 0,
    total,
    payments: payments.map((payment) => {
      const change = payment.method === "Cash" && payment.tenderedAmount && compareDecimals(payment.tenderedAmount, payment.amount) > 0
        ? subtractDecimals(payment.tenderedAmount, payment.amount)
        : "0";
      return { method: payment.method, amount: payment.amount, tenderedAmount: payment.tenderedAmount, changeAmount: change };
    }),
    idempotentReplay: false,
    offline: true,
  };
}

type CheckoutClient = { checkout(cart: CartDraft, payments: CheckoutPayment[]): Promise<CompletedSale> };

/**
 * عميل البيع: من المركز، ويحفظ الفاتورة دون اتصال حين لا يصل الطلب.
 * ما دامت فواتير دون اتصال تنتظر الإرسال، تُرسل أولاً؛ وإلا تُحفظ الجديدة بعدها، فيبقى ترتيب الأرقام كما طُبع.
 */
export function offlineCheckoutClient(session: DeviceSession, userId: string, base: CheckoutClient, now = () => new Date()): CheckoutClient {
  if (!session.follower) return base;
  return {
    async checkout(cart, payments) {
      if (!workingOffline(session)) {
        const waiting = (await pendingEntries()).some((entry) => entry.kind === SALE_KIND);
        const stillWaiting = waiting && (await flushOutbox()).remaining > 0
          && (await pendingEntries()).some((entry) => entry.kind === SALE_KIND);
        if (!stillWaiting) {
          try {
            const completed = await base.checkout(cart, payments);
            // البيع تم على المركز: تعذر حفظ الرقم التالي على الجهاز لا يجعله فاشلاً.
            if (completed.saleNumber) await rememberNextSaleNumber(session.deviceId, completed.saleNumber + 1).catch(() => undefined);
            return completed;
          } catch (error) {
            // رد من المركز (رفض واضح): يبقى كما هو. انقطاع: تُحفظ الفاتورة؛ إن كانت وصلت فعلاً فإعادة الإرسال لا تكررها.
            if (!isConnectionFailure(error)) throw error;
            reportUnreachable();
          }
        }
      }
      // تحقق قبل أخذ رقم: فاتورة لا تُباع دون اتصال لا تستهلك رقماً.
      offlineCompletedSale(cart, payments, null);
      const saleNumber = await takeOfflineSaleNumber(session.deviceId);
      const completed = offlineCompletedSale(cart, payments, saleNumber);
      const soldAt = now().toISOString();
      const payload: OfflineSalePayload = {
        cartId: cart.cartId,
        body: checkoutBody(cart, payments, { soldAt, saleNumber, cashierUserId: userId }),
        saleNumber,
        total: completed.total,
        soldAt,
      };
      // معرّف الطابور هو رقم السلة: حفظ الفاتورة نفسها مرتين لا يكررها.
      await enqueue(SALE_KIND, payload, userId, cart.cartId, now());
      return completed;
    },
  };
}

/** مُرسِل الفواتير المحفوظة: نفس السلة مرة أخرى لا تكرر البيع على المركز (CartID). */
export function saleSender(session: DeviceSession) {
  return async (entry: OutboxEntry): Promise<SendResult> => {
    const payload = entry.payload as OfflineSalePayload;
    const response = await fetch("/api/pos/checkout", {
      method: "POST",
      credentials: "include",
      headers: { "Content-Type": "application/json", ...deviceHeaders(session), "X-XtraPOS-Background": "1", ...(await uploadGrantHeaders()) },
      body: payload.body,
    });
    if (response.ok) {
      const body = (await response.json().catch(() => ({}))) as { saleNumber?: number };
      if (body.saleNumber) await rememberNextSaleNumber(session.deviceId, body.saleNumber + 1);
      return { outcome: "sent" };
    }
    const body = (await response.json().catch(() => ({}))) as { message?: string };
    if (response.status === 401) return { outcome: "retry", reason: "سجّل الدخول متصلاً لإرسال الفواتير المحفوظة." };
    if (response.status >= 500 || response.status === 408 || response.status === 429) {
      return { outcome: "retry", reason: body.message || "المركز غير متاح الآن." };
    }
    return { outcome: "rejected", reason: body.message || `رفض المركز الفاتورة (${response.status}).` };
  };
}
