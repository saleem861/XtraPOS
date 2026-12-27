import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";
import type { LinkedUnit, UnitPrice } from "./linkedUnits";
import { parseAmount, supplierKey } from "./purchases";

// «إضافة صنف»: القوائم، تركيب الاسم، سلّم الأسعار، والطلب إلى الخادم.

export type AttributeKind = "Type" | "Manufacturer" | "Taste" | "Color" | "Size" | "Packing" | "Category" | "CountryOfOrigin" | "Supplier";

export interface AttributeValue {
  attributeValueId: string;
  value: string;
  valueEnglish?: string | null;
  excludeFromName: boolean;
  sortOrder: number;
}

export interface AttributeKindList {
  kindCode: AttributeKind;
  displayName: string;
  nameOrder: number | null;
  isRequired: boolean;
  sortOrder: number;
  values: AttributeValue[];
}

export interface PriceTypeView {
  priceCode: string;
  priceName: string;
  sortOrder: number;
}

export interface ItemCreateSetup {
  suggestedNumber: string;
  kinds: AttributeKindList[];
  priceTypes: PriceTypeView[];
  /** صفحة الجرد الافتراضية: التالية لصفحة آخر صنف عُرِّف (تدور بعد 12). */
  suggestedInventoryPage?: number;
}

export interface CreateItemInput {
  requestId: string;
  itemNumber: string;
  itemName: string;
  nameIsManual: boolean;
  itemType?: string;
  manufacturer?: string;
  taste?: string;
  color?: string;
  size?: string;
  packing?: string;
  classification?: string;
  countryOfOrigin?: string;
  defaultSupplier?: string;
  unitsPerPackage: number;
  internalUnitItemNumber?: string;
  isActive: boolean;
  isProhibited: boolean;
  isPublishedOnline: boolean;
  unitCost?: number | null;
  prices: { priceCode: string; price: number }[];
  inventoryImportant: boolean;
  inventoryPage?: number | null;
}

export interface ItemImageRequest {
  contentType: string;
  fullImage: string;
  thumbImage: string;
  fullWidth: number;
  fullHeight: number;
}

/** «تفاصيل الصنف»: الصنف كاملاً كما يُعبّأ في نموذج الإضافة. التكلفة تصل للمدير والمشرف فقط. */
export interface ItemFullView {
  itemId: string;
  itemNumber: string;
  itemName: string;
  nameIsManual: boolean;
  itemType?: string | null;
  manufacturer?: string | null;
  taste?: string | null;
  color?: string | null;
  size?: string | null;
  packing?: string | null;
  classification?: string | null;
  countryOfOrigin?: string | null;
  defaultSupplier?: string | null;
  isActive: boolean;
  isProhibited: boolean;
  isPublishedOnline: boolean;
  rowVersion: string;
  prices: { priceCode: string; priceName: string; price?: number | null }[];
  unitsPerPackage: number;
  internalUnitItemNumber?: string | null;
  internalUnitItemName?: string | null;
  costVisible: boolean;
  unitCost?: number | null;
  inventoryImportant: boolean;
  inventoryPage?: number | null;
  canEdit: boolean;
  readOnly: boolean;
  readOnlyMessage?: string | null;
}

export interface UpdateItemFullInput {
  rowVersion: string;
  itemName: string;
  nameIsManual: boolean;
  itemType?: string;
  manufacturer?: string;
  taste?: string;
  color?: string;
  size?: string;
  packing?: string;
  classification?: string;
  countryOfOrigin?: string;
  defaultSupplier?: string;
  unitsPerPackage: number;
  internalUnitItemNumber?: string;
  isActive: boolean;
  isProhibited: boolean;
  isPublishedOnline: boolean;
  unitCost?: number | null;
  prices: { priceCode: string; price: number }[];
  inventoryImportant: boolean;
  inventoryPage?: number | null;
}

export interface CreatedItem {
  itemId: string;
  itemNumber: string;
  itemName: string;
  existing: boolean;
}

/** الخصائص التي يتركّب منها الاسم، بترتيبها. */
export const NAME_KINDS: AttributeKind[] = ["Type", "Manufacturer", "Taste", "Color", "Size", "Packing"];

export type AttributeValues = Partial<Record<AttributeKind, string>>;

/** القيمة كما في القائمة (بلا فرق الهمزات والتاء المربوطة والمسافات)، أو null. */
export function findValue(values: AttributeValue[], text: string): AttributeValue | null {
  const key = supplierKey(text);
  return key ? values.find((item) => supplierKey(item.value) === key) ?? null : null;
}

export function matchValues(values: AttributeValue[], text: string, limit = 8): AttributeValue[] {
  const key = supplierKey(text);
  if (!key) return values.slice(0, limit);
  const starts = values.filter((item) => supplierKey(item.value).startsWith(key));
  const contains = values.filter((item) => !starts.includes(item) && supplierKey(item.value).includes(key));
  return [...starts, ...contains].slice(0, limit);
}

/**
 * الاسم = النوع + المصنع + النكهة + اللون + الحجم + التبكيت.
 * القيم المعلَّمة «لا تدخل في الاسم» (عام، عادي) تُترك كاملة، لا تُحذف من داخل الكلمات كما في القديم.
 */
export function composeName(selected: AttributeValues, kinds: AttributeKindList[]): string {
  const parts: string[] = [];
  for (const kind of NAME_KINDS) {
    const text = (selected[kind] ?? "").trim();
    if (!text) continue;
    const list = kinds.find((item) => item.kindCode === kind)?.values ?? [];
    const known = findValue(list, text);
    if (known?.excludeFromName) continue;
    parts.push(known?.value ?? text);
  }
  return parts.join(" ").replace(/\s+/g, " ").trim();
}

/** أسعار السلّم المحسوبة من الجملة والعادي، بترتيب الشاشة. */
export const LADDER: { code: string; label: string }[] = [
  { code: "SpecialCustomer", label: "المميز" },
  { code: "Price3", label: "برونزي" },
  { code: "Price2", label: "فضي" },
  { code: "Price1", label: "ذهبي" },
  { code: "MajorCustomer", label: "مستهلك" },
];

export const DEALER_CODE = "Dealer";
export const RETAIL_CODE = "Price0";

/** تقريب لأقرب 0.5 بتقريب المصرفي على الضعف (كما في النظام القديم: Math.Round(x×2)/2). */
export function roundHalf(value: number): number {
  const doubled = Math.round(value * 2 * 1e6) / 1e6;
  const floor = Math.floor(doubled);
  const fraction = doubled - floor;
  const rounded = fraction > 0.5 ? floor + 1 : fraction < 0.5 ? floor : floor % 2 === 0 ? floor : floor + 1;
  return rounded / 2;
}

/**
 * ف = العادي − الجملة؛ المميز = العادي − ف/4؛ ثم برونزي، فضي، ذهبي، مستهلك: كلٌّ = السابق − ف/6.
 * السلسلة تُحسب قبل التقريب، ثم يُقرَّب كل سعر لأقرب 0.5. بلا جملة أو عادي لا يُحسب شيء.
 */
export function priceLadder(dealer: number | null, retail: number | null): Record<string, number> | null {
  if (dealer === null || retail === null || retail <= 0 || dealer < 0) return null;
  const spread = retail - dealer;
  const result: Record<string, number> = {};
  let current = retail - spread / 4;
  result[LADDER[0].code] = roundHalf(current);
  for (const step of LADDER.slice(1)) {
    current -= spread / 6;
    result[step.code] = roundHalf(current);
  }
  return result;
}

/** يحدّث الأسعار المحسوبة ويترك ما عُدِّل يدوياً كما هو. */
export function applyLadder(
  prices: Record<string, string>,
  locked: ReadonlySet<string>,
  dealerText: string,
  retailText: string,
): Record<string, string> {
  const ladder = priceLadder(parseAmount(dealerText), parseAmount(retailText));
  if (!ladder) return prices;
  const next = { ...prices };
  for (const [code, value] of Object.entries(ladder)) {
    if (!locked.has(code)) next[code] = formatPrice(value);
  }
  return next;
}

/** الصفحة التالية بعد صفحة جرد، تدور بعد 12. */
export function nextInventoryPage(page: number | null | undefined): number {
  return page && page >= 1 && page <= 12 ? (page % 12) + 1 : 1;
}

/** صنف الوحدة الجديد من العبوة: التكلفة ÷ العدد، والعادي والجملة ÷ العدد مقرّبين لأعلى رقم صحيح، والسلّم منهما. */
export function unitPricing(
  cost: number | null,
  dealer: number | null,
  retail: number | null,
  units: number,
): { cost: number | null; dealer: number | null; retail: number | null; ladder: Record<string, number> | null } {
  const per = (value: number | null, ceil: boolean) =>
    value === null || units <= 0 ? null : ceil ? Math.ceil(value / units - 1e-9) : Math.round((value / units) * 10000) / 10000;
  const unitDealer = per(dealer, true);
  const unitRetail = per(retail, true);
  return { cost: per(cost, false), dealer: unitDealer, retail: unitRetail, ladder: priceLadder(unitDealer, unitRetail) };
}

export function formatPrice(value: number): string {
  return Number.isInteger(value) ? String(value) : value.toFixed(2).replace(/0$/, "");
}

/** رقم الصنف بأرقام لاتينية وبلا مسافات. */
export function cleanItemNumber(text: string): string {
  return text
    .replace(/[٠-٩]/g, (digit) => String("٠١٢٣٤٥٦٧٨٩".indexOf(digit)))
    .replace(/[۰-۹]/g, (digit) => String("۰۱۲۳۴۵۶۷۸۹".indexOf(digit)))
    .replace(/\s+/g, "");
}

const genericServerText = new Set([
  "Internal Server Error",
  "Bad Request",
  "Not Found",
  "Forbidden",
  "Conflict",
  "Unauthorized",
  "An error occurred while processing your request.",
  "One or more validation errors occurred.",
]);

/** أسماء حقول الصنف كما يراها المستخدم، لأخطاء التحقق التي يرجعها الخادم باسم الحقل. */
const itemFieldNames: Record<string, string> = {
  itemnumber: "رقم الصنف",
  itemname: "اسم الصنف",
  itemtype: "النوع",
  manufacturer: "المصنع",
  taste: "النكهة",
  color: "اللون",
  size: "الحجم",
  packing: "التعبئة",
  classification: "التصنيف",
  countryoforigin: "بلد المنشأ",
  defaultsupplier: "المزود",
  unitsperpackage: "عدد الوحدات",
  internalunititemnumber: "رقم صنف الوحدة",
  unitcost: "التكلفة",
  prices: "الأسعار",
  price: "السعر",
  inventorypage: "صفحة الجرد",
  rowversion: "إصدار الصنف",
};

function fieldLabel(key: string): string | null {
  // "$.prices[0].price" أو "Prices[0].Price" أو "request" → آخر اسم حقل معروف.
  const parts = key.replace(/^\$\.?/, "").split(/[.[\]]+/).filter((part) => part && !/^\d+$/.test(part));
  for (let index = parts.length - 1; index >= 0; index -= 1) {
    const label = itemFieldNames[parts[index].toLowerCase()];
    if (label) return label;
  }
  return null;
}

/** أخطاء التحقق (ProblemDetails.errors): «قيمة غير صحيحة في: رقم الصنف، السعر». */
function validationText(body: unknown): string | null {
  const errors = (body as { errors?: unknown } | null)?.errors;
  if (!errors || typeof errors !== "object") return null;
  const labels = distinct(Object.keys(errors).map(fieldLabel).filter((label): label is string => !!label));
  return labels.length ? `قيمة غير صحيحة أو ناقصة في: ${labels.join("، ")}. صحّحها ثم احفظ.` : null;
}

function distinct(values: string[]): string[] {
  return [...new Set(values)];
}

/** سبب واضح حسب رمز الحالة، حين لا يرسل الخادم نصاً عربياً. */
export function statusReason(status: number): string | null {
  if (status === 400) return "بيانات الصنف غير صحيحة أو ناقصة. راجع الحقول ثم احفظ.";
  if (status === 403) return "ليست لديك صلاحية حفظ الأصناف. اطلبها من المدير.";
  if (status === 404) return "الصنف غير موجود؛ ربما حُذف أو أُوقف من جهاز آخر. ارجع إلى قائمة الأصناف وحدّثها.";
  if (status === 409) return "عُدِّل هذا الصنف من جهاز آخر بعد أن فتحته. أعد فتح الصنف ثم أدخل تعديلك واحفظ.";
  if (status === 413) return "حجم البيانات أو الصورة أكبر من المسموح. اختر صورة أصغر.";
  if (status === 502 || status === 503 || status === 504) return "الخادم غير متاح الآن أو لا يصل إلى قاعدة البيانات. انتظر قليلاً ثم أعد المحاولة.";
  if (status >= 500) return "حدث خطأ في الخادم أثناء الحفظ، ولم يُحفظ شيء. أعد المحاولة، وإن تكرر أبلغ الدعم.";
  return null;
}

export const connectionFailureText = "تعذر الاتصال بالخادم. تأكد من اتصال الإنترنت ثم أعد المحاولة.";

/** fetch مع رسالة عربية واضحة عند انقطاع الاتصال (بدل «Failed to fetch»). */
async function send(url: string, init: RequestInit): Promise<Response> {
  try {
    return await fetch(url, init);
  } catch {
    throw new SetupClientError(connectionFailureText);
  }
}

/** نص الخادم كما هو: message ثم detail ثم title. العناوين الإنجليزية العامة لا تُعرض. */
export function serverErrorText(body: unknown, fallback: string): string {
  if (!body || typeof body !== "object") return fallback;
  const record = body as { message?: unknown; detail?: unknown; title?: unknown };
  for (const value of [record.message, record.detail, record.title]) {
    if (typeof value !== "string") continue;
    const text = value.trim();
    if (text && !genericServerText.has(text)) return text;
  }
  return validationText(body) ?? fallback;
}

/** سبب الفشل: نص الخادم إن وُجد، وإلا سبب حسب رمز الحالة، وإلا النص الافتراضي. */
export async function failureText(response: Response, fallback: string): Promise<string> {
  if (response.status === 401) return "انتهت الجلسة. سجّل الدخول مرة أخرى.";
  const byStatus = statusReason(response.status) ?? fallback;
  try {
    return serverErrorText(await response.json(), byStatus);
  } catch {
    return byStatus;
  }
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (!response.ok) throw new SetupClientError(await failureText(response, fallback));
  return (await response.json()) as T;
}

export interface ItemCreateClient {
  setup(): Promise<ItemCreateSetup>;
  create(input: CreateItemInput): Promise<CreatedItem>;
  addValue(kind: AttributeKind, value: string): Promise<AttributeValue>;
  loadFull?(itemId: string): Promise<ItemFullView>;
  saveFull?(itemId: string, input: UpdateItemFullInput): Promise<{ rowVersion: string }>;
  /** الصنف ووحداته المرتبطة من الأصغر؛ فارغة إن لم تكن له وحدات أخرى. */
  loadLinkedUnits?(itemId: string): Promise<LinkedUnit[]>;
  saveLinkedPrices?(itemId: string, units: { itemId: string; prices: UnitPrice[] }[]): Promise<void>;
  /** زر «اقترح»: أول رقم متاح من 400، أو أول رقم متاح بعد after. */
  nextNumber?(after?: string): Promise<string>;
  saveImage?(itemId: string, body: ItemImageRequest): Promise<void>;
}

export function createItemCreateClient(session: DeviceSession): ItemCreateClient {
  const headers = deviceHeaders(session);
  const json = { ...headers, "Content-Type": "application/json" };
  return {
    async setup() {
      return readJson<ItemCreateSetup>(await send("/api/items/create-setup", { credentials: "include", headers }), "تعذر تحميل قوائم الأصناف.");
    },
    async create(input) {
      return readJson<CreatedItem>(
        await send("/api/items", { method: "POST", credentials: "include", headers: json, body: JSON.stringify(input) }),
        "تعذر حفظ الصنف.",
      );
    },
    async addValue(kind, value) {
      return readJson<AttributeValue>(
        await send(`/api/items/attributes/${encodeURIComponent(kind)}`, { method: "POST", credentials: "include", headers: json, body: JSON.stringify({ value }) }),
        "تعذر إضافة القيمة.",
      );
    },
    async loadFull(itemId) {
      return readJson<ItemFullView>(await send(`/api/items/${itemId}/full`, { credentials: "include", headers }), "تعذر تحميل الصنف.");
    },
    async saveFull(itemId, input) {
      return readJson<{ rowVersion: string }>(
        await send(`/api/items/${itemId}/full`, { method: "PUT", credentials: "include", headers: json, body: JSON.stringify(input) }),
        "تعذر حفظ الصنف.",
      );
    },
    async loadLinkedUnits(itemId) {
      return readJson<LinkedUnit[]>(await send(`/api/items/${itemId}/linked-units`, { credentials: "include", headers }), "تعذر تحميل الوحدات المرتبطة.");
    },
    async saveLinkedPrices(itemId, units) {
      const response = await send(`/api/items/${itemId}/linked-units/prices`, { method: "PUT", credentials: "include", headers: json, body: JSON.stringify({ units }) });
      if (!response.ok) throw new SetupClientError(await failureText(response, "تعذر حفظ الأسعار."));
    },
    async nextNumber(after) {
      const query = after && /^\d{1,18}$/.test(after) ? `?after=${after}` : "";
      const result = await readJson<{ itemNumber: string }>(
        await send(`/api/items/next-number${query}`, { credentials: "include", headers }),
        "تعذر اقتراح رقم.",
      );
      return result.itemNumber;
    },
    async saveImage(itemId, body) {
      const response = await send(`/api/items/${itemId}/image`, { method: "PUT", credentials: "include", headers: json, body: JSON.stringify(body) });
      if (!response.ok) throw new SetupClientError(await failureText(response, "تعذر رفع الصورة."));
    },
  };
}
