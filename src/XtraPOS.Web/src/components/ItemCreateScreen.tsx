import { Boxes, CircleCheck, ClipboardCopy, ClipboardPaste, Gauge, Hash, History, Lock, PackagePlus, RefreshCw, RotateCcw, Save, Search, Sparkles, Unlock } from "lucide-react";
import { ScanWrap } from "./ScanButton";
import { distinctBy } from "../distinct";
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from "react";
import {
  applyLadder,
  cleanItemNumber,
  composeName,
  createItemCreateClient,
  DEALER_CODE,
  findValue,
  LADDER,
  nextInventoryPage,
  priceLadder,
  RETAIL_CODE,
  type AttributeKind,
  type AttributeValues,
  type CreateItemInput,
  type ItemCreateClient,
  type ItemCreateSetup,
  type ItemFullView,
  type UpdateItemFullInput,
  unitPricing,
} from "../api/itemCreate";
import { hasPricingChange, suggestPrices, type LinkedUnit, type PricePoint, type UnitPrice, type UnitSuggestion } from "../api/linkedUnits";
import { createItemClient } from "../api/items";
import { formatQuantity, priceLabel } from "../catalog/format";
import type { ItemCatalogClient, ItemListItem } from "../catalog/types";
import { parseAmount } from "../api/purchases";
import type { DeviceSession } from "../types/setup";
import { itemImageBody, type PreparedItemImage } from "../inventory/itemImage";
import { AttributeField } from "./AttributeField";
import { ItemImageField, ItemPhoto } from "./ItemImageField";
import { ItemStockDialog, type ItemStockView } from "./ItemFormDialogs";
import { FullKeyboard, writeFocused } from "./FullKeyboard";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { PosPadCard } from "./PosNumberPad";
import { LinkedUnitPricingDialog, LinkedUnitsCard } from "./LinkedUnitPricing";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import { FailureDialog } from "./FailureDialog";
import { SuccessToast, type SuccessNotice } from "./SuccessToast";
import { mobilePlatform } from "../centralHost/mobile";
import "./purchases.css";
import "./itemCreate.css";

/** نص الخطأ للمستخدم: العربي كما هو؛ رسائل المتصفح الإنجليزية (مثل «Failed to fetch») تُستبدل بالنص الواضح. */
function message(error: unknown, fallback: string): string {
  return error instanceof Error && /[\u0600-\u06FF]/.test(error.message) ? error.message : fallback;
}

function newRequestId(): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") return crypto.randomUUID();
  const hex = () => Math.floor(Math.random() * 0x10000).toString(16).padStart(4, "0");
  return `${hex()}${hex()}-${hex()}-4${hex().slice(1)}-a${hex().slice(1)}-${hex()}${hex()}${hex()}`;
}

/** ترتيب Enter: رقم ← النوع ← المصنع ← النكهة ← اللون ← الحجم ← التبكيت ← التصنيف ← بلد المنشأ ← المزود ← التكلفة ← الجملة ← العادي ← عدد الوحدات ← رقم الوحدة ← حفظ. */
const ATTRIBUTE_STEPS: { kind: AttributeKind; step: number }[] = [
  { kind: "Type", step: 2 },
  { kind: "Manufacturer", step: 3 },
  { kind: "Taste", step: 4 },
  { kind: "Color", step: 5 },
  { kind: "Size", step: 6 },
  { kind: "Packing", step: 7 },
];
const CATEGORY_STEP = 8;
const ORIGIN_STEP = 9;
const SUPPLIER_STEP = 10;
const COST_STEP = 11;
const DEALER_STEP = 12;
const RETAIL_STEP = 13;
const UNITS_STEP = 14;
const UNIT_NUMBER_STEP = 15;
const LAST_STEP = UNIT_NUMBER_STEP;

function focusStep(step: number) {
  const field = document.querySelector<HTMLInputElement | HTMLSelectElement>(`[data-step="${step}"]`);
  if (!field) return;
  field.focus();
  if (field instanceof HTMLInputElement) field.select();
}

export interface FormState {
  number: string;
  attrs: AttributeValues;
  nameManual: boolean;
  nameText: string;
  cost: string;
  dealer: string;
  retail: string;
  ladder: Record<string, string>;
  locked: string[];
  units: string;
  unitNumber: string;
  /** اسم الوحدة الداخلية حين تكون صنفاً آخر؛ فارغ = الصنف نفسه (يتبع اسم الصنف). */
  unitName: string;
  /** عُدِّل عدد الوحدات أو رقم الوحدة يدوياً: لا يُستبدلان عند الخروج من رقم الصنف. */
  unitManual: boolean;
  isActive: boolean;
  isProhibited: boolean;
  isPublished: boolean;
  important: boolean;
  page: string;
}

const EMPTY_FORM: FormState = {
  number: "",
  attrs: {},
  nameManual: false,
  nameText: "",
  cost: "",
  dealer: "",
  retail: "",
  ladder: {},
  locked: [],
  units: "1",
  unitNumber: "",
  unitName: "",
  unitManual: false,
  isActive: true,
  isProhibited: false,
  isPublished: false,
  important: false,
  page: "",
};

/** عند الخروج من رقم الصنف: عدد الوحدات 1 ورقم الوحدة = رقم الصنف، ما لم يُعدَّلا يدوياً. */
export function withUnitDefaults(form: FormState): FormState {
  if (form.unitManual) return form;
  return { ...form, units: "1", unitNumber: cleanItemNumber(form.number), unitName: "" };
}

/** القيم الإلزامية والمقيَّدة بالقوائم قبل الإرسال؛ يعيد رسالة الخطأ الأولى أو null. */
export function validateItemForm(form: FormState, setup: ItemCreateSetup, name: string): string | null {
  if (!cleanItemNumber(form.number)) return "اكتب رقم الصنف.";
  for (const kind of setup.kinds) {
    const text = (form.attrs[kind.kindCode] ?? "").trim();
    if (!text) {
      if (kind.isRequired) return `اختر ${kind.displayName}.`;
      continue;
    }
    if (!findValue(kind.values, text)) return `«${text}» غير موجودة في قائمة ${kind.displayName}. أضفها بزر +.`;
  }
  if (!name.trim()) return "اسم الصنف فارغ. اختر الخصائص أو اكتب الاسم.";
  const retail = parseAmount(form.retail);
  if (retail === null || retail <= 0) return "اكتب السعر العادي.";
  for (const [label, text] of [["التكلفة", form.cost], ["الجملة", form.dealer]] as const) {
    if (text.trim() && (parseAmount(text) === null || (parseAmount(text) ?? 0) < 0)) return `${label} غير صحيحة.`;
  }
  for (const step of LADDER) {
    const text = form.ladder[step.code] ?? "";
    if (text.trim() && (parseAmount(text) === null || (parseAmount(text) ?? 0) < 0)) return `سعر ${step.label} غير صحيح.`;
  }
  const units = parseAmount(form.units);
  if (units === null || units <= 0) return "عدد الوحدات يجب أن يكون أكبر من صفر.";
  if (units !== 1 && !cleanItemNumber(form.unitNumber)) return "اكتب رقم الوحدة الأساسية لهذه العبوة.";
  if (units !== 1 && cleanItemNumber(form.unitNumber) === cleanItemNumber(form.number)) return "العبوة تحتاج رقم صنف الوحدة الداخلية (غير رقم الصنف نفسه).";
  if (!form.important && !form.page) return "اختر تصنيف الجرد: «مهم» أو صفحة.";
  return null;
}

export function buildCreateInput(form: FormState, setup: ItemCreateSetup, name: string, requestId: string): CreateItemInput {
  const pick = (kind: AttributeKind) => {
    const list = setup.kinds.find((item) => item.kindCode === kind)?.values ?? [];
    const text = (form.attrs[kind] ?? "").trim();
    return text ? findValue(list, text)?.value ?? text : undefined;
  };
  const codes = new Set(setup.priceTypes.map((type) => type.priceCode));
  const prices: { priceCode: string; price: number }[] = [];
  const retail = parseAmount(form.retail);
  if (retail !== null) prices.push({ priceCode: RETAIL_CODE, price: retail });
  const dealer = parseAmount(form.dealer);
  if (dealer !== null && codes.has(DEALER_CODE)) prices.push({ priceCode: DEALER_CODE, price: dealer });
  for (const step of LADDER) {
    const value = parseAmount(form.ladder[step.code] ?? "");
    if (value !== null && codes.has(step.code)) prices.push({ priceCode: step.code, price: value });
  }
  const unitNumber = cleanItemNumber(form.unitNumber);
  const page = form.important ? null : Number(form.page) || null;
  return {
    requestId,
    itemNumber: cleanItemNumber(form.number),
    itemName: name.trim(),
    nameIsManual: form.nameManual,
    itemType: pick("Type"),
    manufacturer: pick("Manufacturer"),
    taste: pick("Taste"),
    color: pick("Color"),
    size: pick("Size"),
    packing: pick("Packing"),
    classification: pick("Category"),
    countryOfOrigin: pick("CountryOfOrigin"),
    defaultSupplier: pick("Supplier"),
    unitsPerPackage: parseAmount(form.units) ?? 1,
    internalUnitItemNumber: unitNumber || undefined,
    isActive: form.isActive,
    isProhibited: form.isProhibited,
    isPublishedOnline: form.isPublished,
    unitCost: parseAmount(form.cost),
    prices,
    inventoryImportant: form.important,
    inventoryPage: page,
  };
}

function fullPrice(view: ItemFullView, code: string): number | null {
  return view.prices.find((price) => price.priceCode === code)?.price ?? null;
}

function amountText(value: number | null | undefined): string {
  return value === null || value === undefined ? "" : String(Number(value));
}

/**
 * «تفاصيل الصنف»: قيم الصنف في نموذج الإضافة. الاسم لا يُعاد تركيبه عند الفتح (القرار 2): يبقى «يدوياً»
 * إلا إن طابق التركيب التلقائي. سعر السلّم المخالف للحساب يُعدّ معدَّلاً يدوياً فلا يُستبدل.
 */
export function formFromFull(view: ItemFullView, kinds: ItemCreateSetup["kinds"]): FormState {
  const attrs: AttributeValues = {
    Type: view.itemType ?? "",
    Manufacturer: view.manufacturer ?? "",
    Taste: view.taste ?? "",
    Color: view.color ?? "",
    Size: view.size ?? "",
    Packing: view.packing ?? "",
    Category: view.classification ?? "",
    CountryOfOrigin: view.countryOfOrigin ?? "",
    Supplier: view.defaultSupplier ?? "",
  };
  const priceOf = (code: string) => amountText(view.prices.find((price) => price.priceCode === code)?.price);
  const retail = priceOf(RETAIL_CODE);
  const dealer = priceOf(DEALER_CODE);
  const ladder: Record<string, string> = {};
  for (const step of LADDER) ladder[step.code] = priceOf(step.code);
  const computed = priceLadder(parseAmount(dealer), parseAmount(retail));
  const locked = LADDER
    .filter((step) => ladder[step.code] !== "" && (!computed || Math.abs((computed[step.code] ?? 0) - Number(ladder[step.code])) > 1e-9))
    .map((step) => step.code);
  const automatic = composeName(attrs, kinds);
  return {
    ...EMPTY_FORM,
    number: view.itemNumber,
    attrs,
    nameManual: view.nameIsManual || automatic !== view.itemName,
    nameText: view.itemName,
    cost: amountText(view.unitCost),
    dealer,
    retail,
    ladder,
    locked,
    units: amountText(view.unitsPerPackage) || "1",
    unitNumber: view.internalUnitItemNumber ?? view.itemNumber,
    unitName: view.internalUnitItemNumber && view.internalUnitItemNumber !== view.itemNumber ? view.internalUnitItemName ?? "" : "",
    unitManual: true,
    isActive: view.isActive,
    isProhibited: view.isProhibited,
    isPublished: view.isPublishedOnline,
    important: view.inventoryImportant,
    page: view.inventoryPage ? String(view.inventoryPage) : "",
  };
}

export function buildUpdateInput(form: FormState, setup: ItemCreateSetup, name: string, view: ItemFullView): UpdateItemFullInput {
  const base = buildCreateInput(form, setup, name, "");
  const unitChanged = base.unitsPerPackage !== view.unitsPerPackage
    || (base.internalUnitItemNumber ?? view.itemNumber) !== (view.internalUnitItemNumber ?? view.itemNumber);
  return {
    rowVersion: view.rowVersion,
    itemName: base.itemName,
    nameIsManual: base.nameIsManual,
    itemType: base.itemType,
    manufacturer: base.manufacturer,
    taste: base.taste,
    color: base.color,
    size: base.size,
    packing: base.packing,
    classification: base.classification,
    countryOfOrigin: base.countryOfOrigin,
    defaultSupplier: base.defaultSupplier,
    unitsPerPackage: base.unitsPerPackage,
    internalUnitItemNumber: base.internalUnitItemNumber ?? view.itemNumber,
    isActive: base.isActive,
    isProhibited: base.isProhibited,
    isPublishedOnline: base.isPublishedOnline,
    // التكلفة تُرسل فقط إن تغيّرت (أو تغيّرت الوحدة): حفظ تعديل آخر لا يعيد كتابة تكلفة الوحدات المرتبطة.
    unitCost: view.costVisible && (base.unitCost !== (view.unitCost ?? null) || unitChanged) ? base.unitCost : null,
    prices: base.prices,
    inventoryImportant: base.inventoryImportant,
    inventoryPage: base.inventoryPage,
  };
}

/** «نسخ الخصائص»: كل ما يُنسخ من صنف للصق في صنف جديد (لا الرقم ولا الصورة ولا «مهم» ولا الصفحة ولا الوحدة). */
const CLIPBOARD_KEY = "xtrapos.itemClipboard";

type ItemClipboard = Pick<FormState, "attrs" | "cost" | "dealer" | "retail" | "ladder" | "locked" | "isActive" | "isProhibited" | "isPublished">;

export function copyItemProperties(form: FormState): void {
  const data: ItemClipboard = {
    attrs: form.attrs,
    cost: form.cost,
    dealer: form.dealer,
    retail: form.retail,
    ladder: form.ladder,
    locked: form.locked,
    isActive: form.isActive,
    isProhibited: form.isProhibited,
    isPublished: form.isPublished,
  };
  try {
    window.localStorage.setItem(CLIPBOARD_KEY, JSON.stringify(data));
  } catch {
    // بلا تخزين: لا نسخ.
  }
}

export function readItemClipboard(): ItemClipboard | null {
  try {
    const text = window.localStorage.getItem(CLIPBOARD_KEY);
    return text ? JSON.parse(text) as ItemClipboard : null;
  } catch {
    return null;
  }
}

/** «لصق الخصائص» في صنف جديد: الاسم يتركّب من جديد، والصفحة كما هي (التالية)، والوحدة 1 برقم الصنف نفسه. */
export function pasteItemProperties(form: FormState, data: ItemClipboard): FormState {
  return {
    ...form,
    attrs: { ...data.attrs },
    nameManual: false,
    nameText: "",
    cost: data.cost,
    dealer: data.dealer,
    retail: data.retail,
    ladder: { ...data.ladder },
    locked: [...data.locked],
    isActive: data.isActive,
    isProhibited: data.isProhibited,
    isPublished: data.isPublished,
    units: "1",
    unitNumber: cleanItemNumber(form.number),
    unitName: "",
    unitManual: false,
  };
}

/**
 * «إضافة صنف»: الاسم يتركّب من الخصائص ويمكن تعديله، والخصائص من قوائم مع زر «+»،
 * وسلّم الأسعار يُحسب من الجملة والعادي ويثبت كل سعر عُدِّل يدوياً.
 */
export function ItemCreateScreen({ session, client: injected, canManageLists = true, canCorrectQuantity = false, onBack, onOpenItem, mode = "create", itemId, catalog }: {
  session?: DeviceSession;
  client?: ItemCreateClient;
  canManageLists?: boolean;
  /** «تصحيح الكمية» في نافذة المخزون (Inventory.CorrectQuantity). */
  canCorrectQuantity?: boolean;
  onBack: () => void;
  /** فتح بطاقة صنف آخر (وحدة مرتبطة) مكان هذه. */
  onOpenItem?: (itemId: string) => void;
  /** edit: «تفاصيل الصنف» بنفس الشاشة، مع أزرار «المخزون» و«الحركة» و«سرعة الصنف». */
  mode?: "create" | "edit";
  itemId?: string;
  catalog?: ItemCatalogClient;
}) {
  const client = useMemo(() => injected ?? createItemCreateClient(session!), [injected, session]);
  const editing = mode === "edit" && !!itemId;
  const [full, setFull] = useState<ItemFullView | null>(null);
  const [dialog, setDialog] = useState<null | ItemStockView>(null);
  const [photoVersion, setPhotoVersion] = useState(0);
  const items = useMemo(() => catalog ?? (session ? createItemClient(session) : undefined), [catalog, session]);
  const [suggestedPage, setSuggestedPage] = useState(1);
  const [hasClipboard, setHasClipboard] = useState(() => readItemClipboard() !== null);
  // الوحدة الداخلية حين تكون صنفاً آخر: كميتها في هذا الفرع (الملاحظة 3).
  const [linkedUnits, setLinkedUnits] = useState<LinkedUnit[]>([]);
  /** نافذة «تسعير الوحدات المرتبطة» بعد حفظ سعر أو تكلفة. */
  const [unitPricingOpen, setUnitPricingOpen] = useState<{ units: LinkedUnit[]; suggestions: UnitSuggestion[] } | null>(null);
  /** النموذج كما حُمّل أو حُفظ آخر مرة: للتنبيه قبل فتح وحدة أخرى بتعديلات غير محفوظة. */
  const baseline = useRef("");
  const [unitStock, setUnitStock] = useState<{ number: string; quantity: number | null } | null>(null);
  const [pickUnit, setPickUnit] = useState(false);
  const [defineUnit, setDefineUnit] = useState<{ number: string; packing: string } | null>(null);
  const [setup, setSetup] = useState<ItemCreateSetup | null>(null);
  const [form, setForm] = useState<FormState>(EMPTY_FORM);
  const [image, setImage] = useState<PreparedItemImage | null>(null);
  const [imageKey, setImageKey] = useState(0);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  /** فشل الحفظ يظهر في نافذة منبثقة واضحة، لا سطراً قد لا يُرى في أعلى النموذج. */
  const [saveFailure, setSaveFailure] = useState<{ title: string; message: string } | null>(null);
  const [info, setInfo] = useState("");
  /** نجاح الحفظ يظهر وسط الشاشة، لا سطراً في أعلى النموذج. */
  const [saved, setSaved] = useState<SuccessNotice | null>(null);
  const [adding, setAdding] = useState<{ kind: AttributeKind; label: string; text: string; step: number } | null>(null);
  const [keyboardVisible] = useFullKeyboardVisible();
  const desktopKeyboard = typeof window.matchMedia === "function" && window.matchMedia("(pointer: fine) and (hover: hover)").matches;
  // الخانة التي يُنقل إليها المؤشر بعد أن تُرسم فعلاً (بعد التحميل)، لا بمهلة ثابتة قد تسبق ظهورها.
  const [focusRequest, setFocusRequest] = useState<number | null>(null);
  // يبقى المعرّف نفسه عند إعادة المحاولة بعد انقطاع، فلا يتكرر الصنف. أي تعديل يجدّده.
  const requestId = useRef<string | null>(null);

  const kinds = useMemo(() => setup?.kinds ?? [], [setup]);
  const kindOf = useCallback((kind: AttributeKind) => kinds.find((item) => item.kindCode === kind), [kinds]);
  const autoName = useMemo(() => composeName(form.attrs, kinds), [form.attrs, kinds]);
  const name = form.nameManual ? form.nameText : autoName;
  const locked = useMemo(() => new Set(form.locked), [form.locked]);
  const priceCodes = useMemo(() => new Set(setup?.priceTypes.map((type) => type.priceCode) ?? []), [setup]);
  const ladder = LADDER.filter((step) => priceCodes.has(step.code));

  const load = useCallback(async (keepForm: boolean) => {
    setLoading(true);
    try {
      const data = await client.setup();
      setSetup(data);
      if (editing && itemId && client.loadFull) {
        const view = await client.loadFull(itemId);
        setFull(view);
        const loaded = formFromFull(view, data.kinds);
        baseline.current = JSON.stringify(loaded);
        if (!keepForm) setForm(loaded);
        // القسم للعرض: تعذّر تحميله (المركز غير متاح مثلاً) لا يمنع فتح الصنف.
        void client.loadLinkedUnits?.(itemId).then(setLinkedUnits).catch(() => setLinkedUnits([]));
      } else {
        const page = data.suggestedInventoryPage ?? 1;
        setSuggestedPage(page);
        setForm((current) => keepForm ? current : { ...EMPTY_FORM, page: String(page) });
      }
      setError("");
      if (!keepForm) setFocusRequest(editing ? 2 : 1);
    } catch (problem) {
      setError(message(problem, "تعذر تحميل قوائم الأصناف."));
    } finally {
      setLoading(false);
    }
  }, [client, editing, itemId]);

  useEffect(() => { void load(false); }, [load]);

  useEffect(() => {
    if (focusRequest === null || loading) return;
    if (!document.querySelector(`[data-step="${focusRequest}"]`)) return;
    focusStep(focusRequest);
    setFocusRequest(null);
  }, [focusRequest, loading, setup, full, form]);

  function update(patch: Partial<FormState>) {
    requestId.current = null;
    setInfo("");
    setForm((current) => ({ ...current, ...patch }));
  }

  function setAttr(kind: AttributeKind, value: string) {
    requestId.current = null;
    setInfo("");
    setForm((current) => ({ ...current, attrs: { ...current.attrs, [kind]: value } }));
  }

  function setBasePrice(field: "dealer" | "retail", value: string) {
    requestId.current = null;
    setInfo("");
    setForm((current) => {
      const next = { ...current, [field]: value };
      return { ...next, ladder: applyLadder(next.ladder, new Set(next.locked), next.dealer, next.retail) };
    });
  }

  function setLadderPrice(code: string, value: string) {
    update({ ladder: { ...form.ladder, [code]: value }, locked: form.locked.includes(code) ? form.locked : [...form.locked, code] });
  }

  function recalculate() {
    update({ locked: [], ladder: applyLadder(form.ladder, new Set(), form.dealer, form.retail) });
  }

  function clearForm() {
    requestId.current = null;
    setError("");
    setInfo("");
    setImage(null);
    setImageKey((current) => current + 1);
    setUnitStock(null);
    setForm({ ...EMPTY_FORM, page: String(suggestedPage) });
    setFocusRequest(1);
  }

  /** «اقترح»: الخانة فارغة ← أول رقم متاح من 400؛ وإلا أول رقم متاح بعد الرقم الظاهر. */
  async function suggestNumber() {
    if (!client.nextNumber || busy) return;
    setError("");
    try {
      const shown = cleanItemNumber(form.number);
      const next = await client.nextNumber(/^\d+$/.test(shown) ? shown : undefined);
      requestId.current = null;
      setInfo("");
      setForm((current) => withUnitDefaults({ ...current, number: next }));
      setFocusRequest(1);
    } catch (failure) {
      setError(message(failure, "تعذر اقتراح رقم."));
    }
  }

  /**
   * الوحدة الداخلية (الملاحظات 2–4): الصنف نفسه، أو صنف موجود (اسمه وكميته)، أو رقم غير معرّف ← نافذة تعريفه.
   * يعيد false إن فُتحت نافذة التعريف (فلا يُحفظ الصنف بعد).
   */
  async function resolveUnit(): Promise<boolean> {
    const number = cleanItemNumber(form.unitNumber);
    const own = cleanItemNumber(form.number);
    if (!number || number === own) {
      setForm((current) => ({ ...current, unitName: "" }));
      setUnitStock(null);
      return true;
    }
    if (!items) return true;
    try {
      const page = await items.loadItems({ search: number, activity: "all", page: 1, pageSize: 5, sort: "number", exact: true });
      const found = page.items.find((item) => item.itemNumber === number);
      if (found) {
        await chooseUnit(found);
        return true;
      }
      setDefineUnit({ number, packing: form.attrs.Packing ?? "" });
      return false;
    } catch (failure) {
      setError(message(failure, "تعذر البحث عن الوحدة."));
      return true;
    }
  }

  async function chooseUnit(item: ItemListItem) {
    requestId.current = null;
    setForm((current) => ({ ...current, unitNumber: item.itemNumber, unitName: item.itemName, unitManual: true }));
    setPickUnit(false);
    setUnitStock({ number: item.itemNumber, quantity: null });
    if (!items) return;
    try {
      const stock = await items.loadInventory(item.itemId);
      setUnitStock({ number: item.itemNumber, quantity: stock.onHandQuantity ?? 0 });
    } catch {
      // الكمية للعرض فقط.
    }
  }

  function useOwnUnit() {
    update({ unitNumber: cleanItemNumber(form.number), unitName: "", unitManual: false });
    setUnitStock(null);
  }

  /** نافذة «تعريف صنف الوحدة»: بخصائص الصنف الجديد، والتكلفة ÷ العدد، والعادي والجملة ÷ العدد لأعلى رقم صحيح. */
  function unitDraft(number: string, packing: string): { form: FormState; name: string } {
    const units = parseAmount(form.units) ?? 1;
    const pricing = unitPricing(parseAmount(form.cost), parseAmount(form.dealer), parseAmount(form.retail), units);
    const attrs: AttributeValues = { ...form.attrs, Packing: packing };
    const draft: FormState = {
      ...form,
      number,
      attrs,
      nameManual: false,
      nameText: "",
      cost: pricing.cost === null ? "" : String(pricing.cost),
      dealer: pricing.dealer === null ? "" : String(pricing.dealer),
      retail: pricing.retail === null ? "" : String(pricing.retail),
      ladder: Object.fromEntries(Object.entries(pricing.ladder ?? {}).map(([code, value]) => [code, String(value)])),
      locked: [],
      units: "1",
      unitNumber: number,
      unitName: "",
      unitManual: false,
    };
    return { form: draft, name: composeName(attrs, kinds) };
  }

  async function addUnit() {
    if (!defineUnit || !setup) return;
    const draft = unitDraft(defineUnit.number, defineUnit.packing);
    const problem = validateItemForm(draft.form, setup, draft.name);
    if (problem) {
      setError(problem);
      return;
    }
    setBusy(true);
    setError("");
    try {
      const created = await client.create(buildCreateInput(draft.form, setup, draft.name, newRequestId()));
      requestId.current = null;
      setForm((current) => ({ ...current, unitNumber: created.itemNumber, unitName: created.itemName, unitManual: true }));
      setUnitStock({ number: created.itemNumber, quantity: 0 });
      setDefineUnit(null);
      setInfo(`عُرِّف صنف الوحدة ${created.itemNumber} — ${created.itemName}.`);
    } catch (failure) {
      setError(message(failure, "تعذر تعريف صنف الوحدة."));
    } finally {
      setBusy(false);
    }
  }

  function copyProperties() {
    copyItemProperties(form);
    setHasClipboard(true);
    setInfo("نُسخت خصائص الصنف.");
  }

  function pasteProperties() {
    const data = readItemClipboard();
    if (!data) return;
    requestId.current = null;
    setForm((current) => pasteItemProperties(current, data));
    setUnitStock(null);
    setInfo("لُصقت الخصائص. راجع رقم الصنف والصفحة ثم احفظ.");
  }

  async function removeImage(id: string) {
    if (!items?.deleteImage || !window.confirm("حذف صورة هذا الصنف؟")) return;
    setError("");
    try {
      await items.deleteImage(id);
      setPhotoVersion((current) => current + 1);
      setInfo("حُذفت صورة الصنف.");
    } catch (failure) {
      setError(message(failure, "تعذر حذف الصورة."));
    }
  }

  function failSave(reason: string, title = editing ? "لم تُحفظ تعديلات الصنف" : "لم يُحفظ الصنف") {
    setError("");
    setInfo("");
    setSaved(null);
    setSaveFailure({ title, message: reason });
  }

  function showSaved(title: string, number: string, itemName: string) {
    setInfo("");
    setSaved((current) => ({ id: (current?.id ?? 0) + 1, title, detail: `${number} — ${itemName}` }));
  }

  /** بعد حفظ الصنف: يحدّث الوحدات المرتبطة، ويفتح نافذة تسعيرها إن تغيّر سعر أو تكلفة. */
  async function offerUnitPricing(id: string, before: PricePoint, after: PricePoint): Promise<boolean> {
    if (!client.loadLinkedUnits) return false;
    try {
      const units = await client.loadLinkedUnits(id);
      setLinkedUnits(units);
      if (units.length < 2 || !client.saveLinkedPrices || !hasPricingChange(before, after)) return false;
      const suggestions = suggestPrices(units, id, before, after);
      if (suggestions.length === 0) return false;
      setUnitPricingOpen({ units, suggestions });
      return true;
    } catch {
      // الصنف حُفظ؛ الوحدات تُسعَّر من بطاقاتها إن تعذّر تحميلها الآن.
      return false;
    }
  }

  async function saveUnitPrices(units: { itemId: string; prices: UnitPrice[] }[]) {
    if (!itemId || !full || !client.saveLinkedPrices) return;
    await client.saveLinkedPrices(itemId, units);
    setUnitPricingOpen(null);
    showSaved("تم حفظ أسعار الوحدات", full.itemNumber, name.trim());
    const own = units.find((unit) => unit.itemId === itemId);
    if (own) {
      const text = (code: string, current: string) => amountText(own.prices.find((price) => price.priceCode === code)?.price) || current;
      const next: FormState = {
        ...form,
        dealer: text(DEALER_CODE, form.dealer),
        retail: text(RETAIL_CODE, form.retail),
        ladder: Object.fromEntries(LADDER.map((step) => [step.code, text(step.code, form.ladder[step.code] ?? "")])),
      };
      baseline.current = JSON.stringify(next);
      setForm(next);
      setFull((current) => current ? {
        ...current,
        prices: current.prices.map((price) => ({ ...price, price: own.prices.find((item) => item.priceCode === price.priceCode)?.price ?? price.price })),
      } : current);
    }
    const saved = new Map(units.map((unit) => [unit.itemId, unit.prices]));
    setLinkedUnits((current) => current.map((unit) => {
      const prices = saved.get(unit.itemId);
      return prices ? { ...unit, prices: [...unit.prices.filter((old) => !prices.some((price) => price.priceCode === old.priceCode)), ...prices] } : unit;
    }));
  }

  function openLinkedUnit(id: string) {
    if (!onOpenItem) return;
    if (!readOnly && JSON.stringify(form) !== baseline.current && !window.confirm("في هذا الصنف تعديلات غير محفوظة. فتح الوحدة الأخرى يلغيها. متابعة؟")) return;
    onOpenItem(id);
  }

  async function save() {
    if (!setup || busy) return;
    // الهاتف والتابليت: تُغلق لوحة مفاتيح الجهاز فلا تغطي رسالة الحفظ.
    const nativeKeyboard = mobilePlatform() !== null;
    if (nativeKeyboard && document.activeElement instanceof HTMLElement) document.activeElement.blur();
    const problem = validateItemForm(form, setup, name);
    if (problem) {
      failSave(problem);
      return;
    }
    if (editing && itemId && full && client.saveFull) {
      setBusy(true);
      setError("");
      try {
        const input = buildUpdateInput(form, setup, name, full);
        const result = await client.saveFull(itemId, input);
        // بلا إعادة تحميل: الإصدار الجديد يكفي للحفظ التالي، والنموذج يبقى كما عدّله المستخدم.
        const before: PricePoint = { cost: full.unitCost ?? null, dealer: fullPrice(full, DEALER_CODE), retail: fullPrice(full, RETAIL_CODE) };
        const after: PricePoint = { cost: full.costVisible ? parseAmount(form.cost) : null, dealer: parseAmount(form.dealer) ?? before.dealer, retail: parseAmount(form.retail) };
        setFull((current) => current ? {
          ...current,
          rowVersion: result.rowVersion,
          unitCost: after.cost ?? current.unitCost,
          unitsPerPackage: input.unitsPerPackage,
          internalUnitItemNumber: input.internalUnitItemNumber,
          prices: current.prices.map((price) => ({ ...price, price: input.prices.find((item) => item.priceCode === price.priceCode)?.price ?? price.price })),
        } : current);
        baseline.current = JSON.stringify(form);
        if (image && client.saveImage) {
          try {
            await client.saveImage(itemId, await itemImageBody(image));
          } catch (failure) {
            failSave(message(failure, "تعذر رفع الصورة."), "حُفظ الصنف، ولم تُرفع الصورة");
            return;
          }
          setImage(null);
          setImageKey((current) => current + 1);
          setPhotoVersion((current) => current + 1);
        }
        if (!(await offerUnitPricing(itemId, before, after))) showSaved("تم حفظ الصنف بنجاح", full.itemNumber, name.trim());
      } catch (failure) {
        failSave(message(failure, "تعذر حفظ الصنف لسبب غير معروف. أعد المحاولة."));
      } finally {
        setBusy(false);
      }
      return;
    }
    requestId.current ??= newRequestId();
    setBusy(true);
    setError("");
    try {
      const created = await client.create(buildCreateInput(form, setup, name, requestId.current));
      if (image && client.saveImage) {
        try {
          await client.saveImage(created.itemId, await itemImageBody(image));
        } catch (failure) {
          failSave(message(failure, "تعذر رفع الصورة."), `حُفظ الصنف ${created.itemNumber}، ولم تُرفع الصورة`);
          return;
        }
        setImage(null);
        setImageKey((current) => current + 1);
      }
      requestId.current = null;
      // بلا إعادة تحميل القوائم كلها بعد كل حفظ: نموذج فارغ والقوائم كما هي (ما أُضيف بزر + موجود فيها).
      // الصفحة التالية للصنف التالي (تدور بعد 12)؛ «مهم» لا يغيّر الدور.
      const next = !form.important && form.page ? nextInventoryPage(Number(form.page)) : suggestedPage;
      setSuggestedPage(next);
      setUnitStock(null);
      setForm({ ...EMPTY_FORM, page: String(next) });
      // المؤشر في خانة الرقم يفتح لوحة أرقام الهاتف فوق الرسالة: هناك نعود إلى أعلى النموذج فقط.
      if (nativeKeyboard) document.querySelector('[data-step="1"]')?.scrollIntoView?.({ block: "center" });
      else setFocusRequest(1);
      showSaved(created.existing ? "الصنف محفوظ سابقاً" : "تم حفظ الصنف بنجاح", created.itemNumber, created.itemName);
    } catch (failure) {
      failSave(message(failure, "تعذر حفظ الصنف لسبب غير معروف. أعد المحاولة."));
    } finally {
      setBusy(false);
    }
  }

  async function addValue() {
    if (!adding || !setup) return;
    const text = adding.text.trim();
    if (!text) {
      setError(`اكتب قيمة ${adding.label}.`);
      return;
    }
    setBusy(true);
    try {
      const value = await client.addValue(adding.kind, text);
      setSetup((current) => current ? {
        ...current,
        kinds: current.kinds.map((kind) => kind.kindCode !== adding.kind || kind.values.some((item) => item.attributeValueId === value.attributeValueId)
          ? kind
          : { ...kind, values: [...kind.values, value].sort((a, b) => a.sortOrder - b.sortOrder) }),
      } : current);
      setAttr(adding.kind, value.value);
      const next = adding.step + 1;
      setAdding(null);
      setError("");
      setFocusRequest(next);
    } catch (failure) {
      setError(message(failure, "تعذر إضافة القيمة."));
    } finally {
      setBusy(false);
    }
  }

  function enterFrom(target: Element | null) {
    const first = editing ? 2 : 1;
    if (!(target instanceof HTMLElement)) { focusStep(first); return; }
    const step = Number(target.dataset.step);
    if (step > 0 && step < LAST_STEP) {
      // في التعديل لا تُتخطّى خانة التكلفة المخفية: التالي الموجود فعلاً.
      for (let next = step + 1; next <= LAST_STEP; next += 1) {
        if (document.querySelector(`[data-step="${next}"]`)) { focusStep(next); return; }
      }
    }
    if (step === LAST_STEP) { void resolveUnit().then((ready) => { if (ready) void save(); }); return; }
    focusStep(first);
  }

  function onEnterKey(event: ReactKeyboardEvent<HTMLElement>) {
    if (event.key !== "Enter") return;
    event.preventDefault();
    event.stopPropagation();
    enterFrom(event.currentTarget);
  }

  function pressPad(key: string) {
    if (key === "Enter") enterFrom(document.activeElement);
    else if (key === "Del") writeFocused("", true, true);
    else if (key === "BS") writeFocused("", true);
    else writeFocused(key);
  }

  function attribute(kind: AttributeKind, step: number) {
    const list = kindOf(kind);
    if (!list) return null;
    return (
      <AttributeField
        key={kind}
        label={list.displayName}
        value={form.attrs[kind] ?? ""}
        values={list.values}
        required={list.isRequired}
        step={step}
        disabled={busy}
        autoFill={kind !== "Supplier"}
        onChange={(value) => setAttr(kind, value)}
        onEnter={() => focusStep(step + 1)}
        onAdd={canManageLists ? (typed) => { setError(""); setAdding({ kind, label: list.displayName, text: typed, step }); } : undefined}
      />
    );
  }

  const readOnly = editing && (!full || !full.canEdit || full.readOnly);
  const showCost = !editing || !!full?.costVisible;
  const actions = editing
    ? [
        { key: "save", label: "حفظ", icon: Save, tone: "is-success", disabled: readOnly, run: () => void save() },
        { key: "stock", label: "المخزون", icon: Boxes, tone: undefined, disabled: !catalog, run: () => setDialog("stock") },
        { key: "moves", label: "الحركة", icon: History, tone: undefined, disabled: !catalog, run: () => setDialog("moves") },
        { key: "speed", label: "سرعة الصنف", icon: Gauge, tone: undefined, disabled: !catalog?.loadReorder, run: () => setDialog("speed") },
        { key: "copy", label: "نسخ الخصائص", icon: ClipboardCopy, tone: undefined, disabled: !full, run: copyProperties },
        { key: "prices", label: "إعادة حساب الأسعار", icon: Sparkles, tone: undefined, disabled: readOnly, run: recalculate },
        { key: "refresh", label: "تحديث", icon: RefreshCw, tone: undefined, disabled: false, run: () => void load(false) },
      ]
    : [
        { key: "save", label: "حفظ الصنف", icon: PackagePlus, tone: "is-success", disabled: false, run: () => void save() },
        { key: "new", label: "صنف جديد", icon: RotateCcw, tone: undefined, disabled: false, run: clearForm },
        { key: "copy", label: "نسخ الخصائص", icon: ClipboardCopy, tone: undefined, disabled: false, run: copyProperties },
        { key: "paste", label: "لصق الخصائص", icon: ClipboardPaste, tone: undefined, disabled: !hasClipboard, run: pasteProperties },
        { key: "prices", label: "إعادة حساب الأسعار", icon: Sparkles, tone: undefined, disabled: false, run: recalculate },
        { key: "refresh", label: "تحديث القوائم", icon: RefreshCw, tone: undefined, disabled: false, run: () => void load(true) },
      ];
  const title = editing ? "تفاصيل الصنف" : "إضافة صنف";

  return (
    <section className={editing ? "new-customer purchase-screen item-create is-edit" : "new-customer purchase-screen item-create"} dir="rtl" aria-label={title} data-own-enter="">
      <ScreenHeader title={title} onBack={onBack} />
      <div className="pos-desktop-shell purchase-layout">
        <div className="pos-main-workspace purchase-main item-create-main" style={{ position: "relative" }}>
          <div className="item-create-body">
          {loading ? <Waiting label="جاري تحميل قوائم الأصناف…" /> : null}
          {busy ? <Waiting variant="overlay" label="يرجى الانتظار…" /> : null}

          {error ? <p className="form-error" role="alert">{error}</p> : null}
          {info ? <p className="purchase-status is-approved" role="status"><CircleCheck aria-hidden="true" />{info}</p> : null}
          {editing && full?.readOnly ? <p className="purchase-status" role="note">{full.readOnlyMessage ?? "للقراءة فقط."}</p> : null}
          {editing && full && !full.canEdit && !full.readOnly ? <p className="purchase-status" role="note">ليست لديك صلاحية تعديل الصنف؛ يُعرض للقراءة فقط.</p> : null}

          {setup && (!editing || full) ? (
            <fieldset className="item-create-fieldset" disabled={readOnly}>
            <div className="item-create-grid">
              <section className="item-create-card item-create-identity" aria-label="الصنف">
                <h3>الصنف</h3>
                <div className="item-create-row">
                  <div className="purchase-field item-create-number">
                    <label htmlFor="item-create-number"><span className="item-field-title">رقم الصنف</span></label>
                    <div className="supplier-bank-row">
                      <input
                        id="item-create-number"
                        data-step={1}
                        value={form.number}
                        inputMode="numeric"
                        maxLength={100}
                        onKeyDown={onEnterKey}
                        onFocus={(event) => event.currentTarget.select()}
                        readOnly={editing}
                        onBlur={() => { if (!editing) setForm((current) => withUnitDefaults(current)); }}
                        onChange={(event) => update({ number: event.target.value })}
                      />
                      {client.nextNumber && !editing ? (
                        <button type="button" className="item-create-suggest" disabled={busy} onMouseDown={(event) => event.preventDefault()} onClick={() => void suggestNumber()}>
                          <Hash aria-hidden="true" />اقترح
                        </button>
                      ) : null}
                    </div>
                  </div>
                  <div className="purchase-field item-create-name">
                    <label htmlFor="item-create-name">
                      اسم الصنف
                      <span className={form.nameManual ? "item-name-chip is-manual" : "item-name-chip"}>{form.nameManual ? "يدوي" : "تلقائي"}</span>
                    </label>
                    <div className="supplier-bank-row">
                      <input
                        id="item-create-name"
                        value={name}
                        maxLength={500}
                        placeholder="يتركّب من الخصائص"
                        onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); event.stopPropagation(); focusStep(2); } }}
                        onChange={(event) => update({ nameManual: true, nameText: event.target.value })}
                      />
                      {form.nameManual ? (
                        <button type="button" className="supplier-bank-add" title="العودة إلى الاسم التلقائي" aria-label="العودة إلى الاسم التلقائي" onClick={() => update({ nameManual: false, nameText: "" })}>
                          <Sparkles aria-hidden="true" />
                        </button>
                      ) : null}
                    </div>
                  </div>
                </div>
                {editing && itemId && !image ? (
                  <ItemPhoto
                    key={photoVersion}
                    load={items?.loadImage}
                    itemId={itemId}
                    size="thumb"
                    alt="صورة الصنف"
                    className="item-create-photo"
                    onRemove={items?.deleteImage ? () => void removeImage(itemId) : undefined}
                  />
                ) : null}
                <ItemImageField key={imageKey} onChange={setImage} />
              </section>

              <section className="item-create-card item-create-attrs" aria-label="الخصائص">
                <h3>الخصائص</h3>
                <div className="item-create-fields">
                  {ATTRIBUTE_STEPS.map(({ kind, step }) => attribute(kind, step))}
                </div>
              </section>

              <section className="item-create-card" aria-label="التصنيف والمصدر">
                <h3>التصنيف والمصدر</h3>
                <div className="item-create-fields">
                  {attribute("Category", CATEGORY_STEP)}
                  {attribute("CountryOfOrigin", ORIGIN_STEP)}
                  {attribute("Supplier", SUPPLIER_STEP)}
                </div>
                <div className="item-create-inventory" role="group" aria-label="تصنيف الجرد">
                  <span className="item-create-sub">تصنيف الجرد</span>
                  <label className="item-toggle">
                    <input type="checkbox" checked={form.important} onChange={(event) => update({ important: event.target.checked })} />
                    مهم
                  </label>
                  <label className="purchase-field item-create-page"><span className="item-field-title">صفحة الجرد</span>
                    <select value={form.important ? "" : form.page} disabled={form.important} onChange={(event) => update({ page: event.target.value })}>
                      {form.important || !form.page ? <option value="" disabled>{form.important ? "—" : "اختر الصفحة"}</option> : null}
                      {Array.from({ length: 12 }, (_, index) => String(index + 1)).map((page) => <option key={page} value={page}>صفحة {page}</option>)}
                    </select>
                  </label>
                </div>
              </section>

              <section className="item-create-card item-create-prices" aria-label="التكلفة والأسعار">
                <h3>التكلفة والأسعار</h3>
                <div className="item-create-fields is-prices">
                  {showCost ? <label className="purchase-field"><span className="item-field-title">التكلفة</span>
                    <input data-step={COST_STEP} value={form.cost} inputMode="decimal" onKeyDown={onEnterKey} onFocus={(event) => event.currentTarget.select()} onChange={(event) => update({ cost: event.target.value })} />
                  </label> : null}
                  <label className="purchase-field"><span className="item-field-title">الجملة</span>
                    <input data-step={DEALER_STEP} value={form.dealer} inputMode="decimal" onKeyDown={onEnterKey} onFocus={(event) => event.currentTarget.select()} onChange={(event) => setBasePrice("dealer", event.target.value)} />
                  </label>
                  <label className="purchase-field item-create-retail"><span className="item-field-title">العادي<span className="item-required" aria-label="إلزامي"> *</span></span>
                    <input data-step={RETAIL_STEP} value={form.retail} inputMode="decimal" onKeyDown={onEnterKey} onFocus={(event) => event.currentTarget.select()} onChange={(event) => setBasePrice("retail", event.target.value)} />
                  </label>
                </div>
                {ladder.length > 0 ? (
                  <div className="item-create-ladder" role="group" aria-label="سلّم الأسعار">
                    {ladder.map((step) => {
                      const isLocked = locked.has(step.code);
                      return (
                        <label key={step.code} className={isLocked ? "purchase-field is-locked" : "purchase-field"}>
                          <span className="item-ladder-label">
                            {isLocked ? <Lock aria-hidden="true" /> : <Unlock aria-hidden="true" />}{step.label}
                          </span>
                          <input
                            value={form.ladder[step.code] ?? ""}
                            inputMode="decimal"
                            aria-label={`سعر ${step.label}${isLocked ? " (معدّل يدوياً)" : ""}`}
                            onFocus={(event) => event.currentTarget.select()}
                            onChange={(event) => setLadderPrice(step.code, event.target.value)}
                          />
                        </label>
                      );
                    })}
                    <button type="button" className="item-create-recalc" disabled={form.locked.length === 0 && !form.retail} onClick={recalculate}>
                      <Sparkles aria-hidden="true" />إعادة الحساب
                    </button>
                  </div>
                ) : null}
              </section>

              <section className="item-create-card item-create-units" aria-label="الوحدة والحالة">
                <h3>الوحدة والحالة</h3>
                <div className="item-create-fields">
                  <label className="purchase-field"><span className="item-field-title">عدد الوحدات</span>
                    <input data-step={UNITS_STEP} value={form.units} inputMode="decimal" onKeyDown={onEnterKey} onFocus={(event) => event.currentTarget.select()} onChange={(event) => update({ units: event.target.value, unitManual: true })} />
                  </label>
                  <div className="purchase-field item-create-unit-number">
                    <label htmlFor="item-create-unit-number"><span className="item-field-title">رقم الوحدة</span></label>
                    <div className="supplier-bank-row">
                      <input
                        id="item-create-unit-number"
                        data-step={UNIT_NUMBER_STEP}
                        value={form.unitNumber}
                        inputMode="numeric"
                        placeholder="الصنف نفسه"
                        onKeyDown={onEnterKey}
                        onFocus={(event) => event.currentTarget.select()}
                        onBlur={() => void resolveUnit()}
                        onChange={(event) => { update({ unitNumber: event.target.value, unitManual: true, unitName: "" }); setUnitStock(null); }}
                      />
                      {items ? (
                        <button type="button" className="item-create-suggest" onMouseDown={(event) => event.preventDefault()} onClick={() => setPickUnit(true)}>
                          <Search aria-hidden="true" />اختيار
                        </button>
                      ) : null}
                      <button type="button" className="item-create-suggest" onMouseDown={(event) => event.preventDefault()} onClick={useOwnUnit}>الصنف نفسه</button>
                    </div>
                  </div>
                  <label className="purchase-field"><span className="item-field-title">اسم الوحدة</span>
                    <input value={form.unitName || name} readOnly tabIndex={-1} className="item-create-readonly" />
                  </label>
                </div>
                {unitStock ? (
                  <p className="purchase-hint item-create-unit-stock" role="status">
                    {unitStock.quantity === null
                      ? `الكمية محسوبة من الصنف ${unitStock.number}...`
                      : `الكمية: ${formatQuantity(unitStock.quantity / (parseAmount(form.units) || 1))} (محسوبة من الصنف ${unitStock.number}: ${formatQuantity(unitStock.quantity)} ÷ ${form.units || 1})`}
                  </p>
                ) : null}
                <div className="item-create-switches">
                  <label className="item-toggle"><input type="checkbox" checked={form.isActive} onChange={(event) => update({ isActive: event.target.checked })} />نشط</label>
                  <label className="item-toggle"><input type="checkbox" checked={form.isProhibited} onChange={(event) => update({ isProhibited: event.target.checked })} />ممنوع البيع</label>
                  <label className="item-toggle"><input type="checkbox" checked={form.isPublished} onChange={(event) => update({ isPublished: event.target.checked })} />منشور على الموقع</label>
                </div>
              </section>
            </div>
            </fieldset>
          ) : null}
          {editing && itemId && full && !loading && linkedUnits.length > 1 ? (
            <LinkedUnitsCard units={linkedUnits} currentId={itemId} costVisible={full.costVisible} onOpen={onOpenItem ? openLinkedUnit : undefined} />
          ) : null}
          </div>

          {desktopKeyboard && !loading ? <KeyboardToggle lettersOnly /> : null}
          {desktopKeyboard && !loading && keyboardVisible && adding === null && dialog === null && !pickUnit && defineUnit === null && unitPricingOpen === null ? <FullKeyboard withPad={false} onEnter={() => pressPad("Enter")} /> : null}
        </div>

        <aside className="pos-sidebar pos-pro purchase-sidebar" aria-label="الإجراءات" onMouseDown={(event) => { if (event.target instanceof Element && event.target.closest("button")) event.preventDefault(); }}>
          <section className="pos-side-card">
            <h3>الإجراءات</h3>
            <div className="pos-quick-grid purchase-actions-grid">
              {actions.map(({ key, label, icon: Icon, tone, disabled, run }) => (
                <button key={key} type="button" className={tone} disabled={busy || loading || !setup || disabled} onClick={run}>
                  <Icon aria-hidden="true" /><span>{label}</span>
                </button>
              ))}
            </div>
          </section>
          <PosPadCard onKey={pressPad} className="purchase-pad-card" />
        </aside>
      </div>

      {adding ? (
        <div className="purchase-dialog-backdrop" role="presentation">
          <div className="purchase-dialog" role="dialog" aria-modal="true" aria-label={`إضافة إلى قائمة ${adding.label}`} data-own-enter="">
            <h3>إضافة إلى قائمة {adding.label}</h3>
            <label className="purchase-field"><span className="item-field-title">القيمة الجديدة</span>
              <input
                autoFocus
                value={adding.text}
                maxLength={200}
                onChange={(event) => setAdding({ ...adding, text: event.target.value })}
                onKeyDown={(event) => { if (event.key === "Enter") { event.preventDefault(); event.stopPropagation(); void addValue(); } }}
              />
            </label>
            {error ? <p className="form-error" role="alert">{error}</p> : null}
            <div className="purchase-dialog-actions">
              <button type="button" className="primary-button" disabled={busy} onClick={() => void addValue()}>حفظ</button>
              <button type="button" onClick={() => { setAdding(null); setError(""); }}>رجوع</button>
            </div>
          </div>
        </div>
      ) : null}
      {pickUnit && items ? <UnitPickDialog items={items} exclude={cleanItemNumber(form.number)} onPick={(item) => void chooseUnit(item)} onClose={() => setPickUnit(false)} /> : null}
      {defineUnit && setup ? (() => {
        const draft = unitDraft(defineUnit.number, defineUnit.packing);
        const packings = kindOf("Packing")?.values ?? [];
        return (
          <div className="purchase-dialog-backdrop" role="presentation">
            <div className="purchase-dialog item-define-unit" role="dialog" aria-modal="true" aria-labelledby="item-define-unit-title">
              <h3 id="item-define-unit-title">تعريف صنف الوحدة {defineUnit.number}</h3>
              <p className="purchase-hint">سيتم تعريف هذا الصنف وتسعيره بناءً على خصائص الصنف الجديد.</p>
              <label className="purchase-field"><span>التعبئة</span>
                <select value={defineUnit.packing} onChange={(event) => setDefineUnit({ ...defineUnit, packing: event.target.value })}>
                  <option value="">—</option>
                  {distinctBy(packings, (item) => item.value).map((item) => <option key={item.attributeValueId} value={item.value}>{item.value}</option>)}
                </select>
              </label>
              <dl className="item-define-unit-summary">
                <div><dt>الاسم</dt><dd>{draft.name || "—"}</dd></div>
                {showCost ? <div><dt>التكلفة</dt><dd>{draft.form.cost || "—"}</dd></div> : null}
                <div><dt>{priceLabel("السعر العادي", "Price0")}</dt><dd>{draft.form.retail || "—"}</dd></div>
                <div><dt>{priceLabel("الجملة", "Dealer")}</dt><dd>{draft.form.dealer || "—"}</dd></div>
              </dl>
              {error ? <p className="form-error" role="alert">{error}</p> : null}
              <div className="purchase-dialog-actions">
                <button type="button" className="primary-button" disabled={busy} onClick={() => void addUnit()}>إضافة</button>
                <button type="button" onClick={() => { setDefineUnit(null); setError(""); }}>إلغاء</button>
              </div>
            </div>
          </div>
        );
      })() : null}
      {unitPricingOpen && full ? (
        <LinkedUnitPricingDialog
          itemLabel={`${full.itemNumber} — ${name.trim()}`}
          units={unitPricingOpen.units}
          suggestions={unitPricingOpen.suggestions}
          costVisible={full.costVisible}
          priceCodes={priceCodes}
          onSave={saveUnitPrices}
          onKeep={() => setUnitPricingOpen(null)}
        />
      ) : null}
      <SuccessToast notice={saved} onClose={() => setSaved(null)} />
      {saveFailure ? <FailureDialog title={saveFailure.title} message={saveFailure.message} onClose={() => setSaveFailure(null)} /> : null}
      {dialog && catalog && itemId ? <ItemStockDialog catalog={catalog} itemId={itemId} initialView={dialog} canCorrectQuantity={canCorrectQuantity} onClose={() => setDialog(null)} /> : null}
    </section>
  );
}

/** نافذة اختيار صنف الوحدة الداخلية: بحث برقم الصنف أو اسمه. */
function UnitPickDialog({ items, exclude, onPick, onClose }: { items: ItemCatalogClient; exclude: string; onPick: (item: ItemListItem) => void; onClose: () => void }) {
  const [search, setSearch] = useState("");
  const [rows, setRows] = useState<ItemListItem[]>([]);
  const [failure, setFailure] = useState("");
  useEffect(() => {
    let cancelled = false;
    const timer = window.setTimeout(() => {
      items.loadItems({ search: search.trim(), activity: "active", page: 1, pageSize: 25, sort: "number" })
        .then((page) => { if (!cancelled) { setRows(page.items.filter((item) => item.itemNumber !== exclude)); setFailure(""); } })
        .catch(() => { if (!cancelled) setFailure("تعذر تحميل الأصناف."); });
    }, 250);
    return () => { cancelled = true; window.clearTimeout(timer); };
  }, [items, search, exclude]);
  return (
    <div className="purchase-dialog-backdrop" role="presentation">
      <div className="purchase-dialog" role="dialog" aria-modal="true" aria-labelledby="item-pick-unit-title">
        <h3 id="item-pick-unit-title">اختيار الوحدة الداخلية</h3>
        <label className="purchase-field"><span>بحث</span>
          <ScanWrap onScan={setSearch}><input autoFocus value={search} placeholder="رقم الصنف أو اسمه" onChange={(event) => setSearch(event.target.value)} /></ScanWrap>
        </label>
        {failure ? <p className="form-error" role="alert">{failure}</p> : null}
        <ul className="item-pick-list">
          {rows.map((item) => (
            <li key={item.itemId}><button type="button" onClick={() => onPick(item)}>{item.itemNumber} — {item.itemName}</button></li>
          ))}
          {rows.length === 0 && !failure ? <li className="purchase-hint">لا نتائج.</li> : null}
        </ul>
        <div className="purchase-dialog-actions">
          <button type="button" onClick={onClose}>إلغاء</button>
        </div>
      </div>
    </div>
  );
}
