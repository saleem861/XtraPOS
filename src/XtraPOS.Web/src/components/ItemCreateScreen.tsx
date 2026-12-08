import { Boxes, CircleCheck, Hash, History, Lock, PackagePlus, RefreshCw, RotateCcw, Save, Sparkles, Unlock } from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from "react";
import {
  applyLadder,
  cleanItemNumber,
  composeName,
  createItemCreateClient,
  DEALER_CODE,
  findValue,
  LADDER,
  priceLadder,
  RETAIL_CODE,
  type AttributeKind,
  type AttributeValues,
  type CreateItemInput,
  type ItemCreateClient,
  type ItemCreateSetup,
  type ItemFullView,
  type UpdateItemFullInput,
} from "../api/itemCreate";
import type { ItemCatalogClient } from "../catalog/types";
import { parseAmount } from "../api/purchases";
import type { DeviceSession } from "../types/setup";
import { itemImageBody, type PreparedItemImage } from "../inventory/itemImage";
import { AttributeField } from "./AttributeField";
import { ItemImageField, ItemPhoto } from "./ItemImageField";
import { ItemMovementsDialog, ItemStockDialog } from "./ItemFormDialogs";
import { FullKeyboard, writeFocused } from "./FullKeyboard";
import { KeyboardToggle, useFullKeyboardVisible } from "./keyboardVisibility";
import { PosPadCard } from "./PosNumberPad";
import { ScreenHeader } from "./ScreenHeader";
import { Waiting } from "./Waiting";
import "./purchases.css";
import "./itemCreate.css";

function message(error: unknown, fallback: string): string {
  return error instanceof Error && error.message ? error.message : fallback;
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
  return { ...form, units: "1", unitNumber: cleanItemNumber(form.number) };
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
    unitCost: view.costVisible ? base.unitCost : null,
    prices: base.prices,
    inventoryImportant: base.inventoryImportant,
    inventoryPage: base.inventoryPage,
  };
}

/**
 * «إضافة صنف»: الاسم يتركّب من الخصائص ويمكن تعديله، والخصائص من قوائم مع زر «+»،
 * وسلّم الأسعار يُحسب من الجملة والعادي ويثبت كل سعر عُدِّل يدوياً.
 */
export function ItemCreateScreen({ session, client: injected, canManageLists = true, onBack, mode = "create", itemId, catalog }: {
  session?: DeviceSession;
  client?: ItemCreateClient;
  canManageLists?: boolean;
  onBack: () => void;
  /** edit: «تفاصيل الصنف» بنفس الشاشة، مع زرَّي «المخزون» و«الحركة». */
  mode?: "create" | "edit";
  itemId?: string;
  catalog?: ItemCatalogClient;
}) {
  const client = useMemo(() => injected ?? createItemCreateClient(session!), [injected, session]);
  const editing = mode === "edit" && !!itemId;
  const [full, setFull] = useState<ItemFullView | null>(null);
  const [dialog, setDialog] = useState<null | "stock" | "moves">(null);
  const [photoVersion, setPhotoVersion] = useState(0);
  const [setup, setSetup] = useState<ItemCreateSetup | null>(null);
  const [form, setForm] = useState<FormState>(EMPTY_FORM);
  const [image, setImage] = useState<PreparedItemImage | null>(null);
  const [imageKey, setImageKey] = useState(0);
  const [loading, setLoading] = useState(true);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [info, setInfo] = useState("");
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
        if (!keepForm) setForm(formFromFull(view, data.kinds));
      } else {
        setForm((current) => keepForm ? current : EMPTY_FORM);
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
    setForm(EMPTY_FORM);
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

  async function save() {
    if (!setup || busy) return;
    const problem = validateItemForm(form, setup, name);
    if (problem) {
      setError(problem);
      return;
    }
    if (editing && itemId && full && client.saveFull) {
      setBusy(true);
      setError("");
      try {
        const saved = await client.saveFull(itemId, buildUpdateInput(form, setup, name, full));
        // بلا إعادة تحميل: الإصدار الجديد يكفي للحفظ التالي، والنموذج يبقى كما عدّله المستخدم.
        setFull((current) => current ? { ...current, rowVersion: saved.rowVersion } : current);
        if (image && client.saveImage) {
          try {
            await client.saveImage(itemId, await itemImageBody(image));
          } catch (failure) {
            setError(`حُفظ الصنف، وتعذّر رفع الصورة. ${message(failure, "")}`.trim());
            return;
          }
          setImage(null);
          setImageKey((current) => current + 1);
          setPhotoVersion((current) => current + 1);
        }
        setInfo(`تم حفظ الصنف: ${full.itemNumber} — ${name.trim()}`);
      } catch (failure) {
        setError(message(failure, "تعذر حفظ الصنف."));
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
          setError(`حُفظ الصنف ${created.itemNumber}، وتعذّر رفع الصورة. ${message(failure, "")}`.trim());
          return;
        }
        setImage(null);
        setImageKey((current) => current + 1);
      }
      requestId.current = null;
      // بلا إعادة تحميل القوائم كلها بعد كل حفظ: نموذج فارغ والقوائم كما هي (ما أُضيف بزر + موجود فيها).
      setForm(EMPTY_FORM);
      setFocusRequest(1);
      setInfo(`${created.existing ? "الصنف محفوظ سابقاً" : "تم حفظ الصنف"}: ${created.itemNumber} — ${created.itemName}`);
    } catch (failure) {
      setError(message(failure, "تعذر حفظ الصنف."));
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
    if (step === LAST_STEP) { void save(); return; }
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
        { key: "prices", label: "إعادة حساب الأسعار", icon: Sparkles, tone: undefined, disabled: readOnly, run: recalculate },
        { key: "refresh", label: "تحديث", icon: RefreshCw, tone: undefined, disabled: false, run: () => void load(false) },
      ]
    : [
        { key: "save", label: "حفظ الصنف", icon: PackagePlus, tone: "is-success", disabled: false, run: () => void save() },
        { key: "new", label: "صنف جديد", icon: RotateCcw, tone: undefined, disabled: false, run: clearForm },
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
                {editing && itemId ? (
                  <ItemPhoto key={photoVersion} load={catalog?.loadImage} itemId={itemId} size="thumb" alt="صورة الصنف" className="item-create-photo" />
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
                      <option value="">بلا صفحة</option>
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
                  <label className="purchase-field"><span className="item-field-title">رقم الوحدة</span>
                    <input data-step={UNIT_NUMBER_STEP} value={form.unitNumber} inputMode="numeric" placeholder="الصنف نفسه" onKeyDown={onEnterKey} onFocus={(event) => event.currentTarget.select()} onChange={(event) => update({ unitNumber: event.target.value, unitManual: true })} />
                  </label>
                </div>
                <div className="item-create-switches">
                  <label className="item-toggle"><input type="checkbox" checked={form.isActive} onChange={(event) => update({ isActive: event.target.checked })} />نشط</label>
                  <label className="item-toggle"><input type="checkbox" checked={form.isProhibited} onChange={(event) => update({ isProhibited: event.target.checked })} />ممنوع البيع</label>
                  <label className="item-toggle"><input type="checkbox" checked={form.isPublished} onChange={(event) => update({ isPublished: event.target.checked })} />منشور على الموقع</label>
                </div>
              </section>
            </div>
            </fieldset>
          ) : null}
          </div>

          {desktopKeyboard && !loading ? <KeyboardToggle lettersOnly /> : null}
          {desktopKeyboard && !loading && keyboardVisible && adding === null && dialog === null ? <FullKeyboard withPad={false} onEnter={() => pressPad("Enter")} /> : null}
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
      {dialog === "stock" && catalog && itemId ? <ItemStockDialog catalog={catalog} itemId={itemId} onClose={() => setDialog(null)} /> : null}
      {dialog === "moves" && catalog && itemId ? <ItemMovementsDialog catalog={catalog} itemId={itemId} onClose={() => setDialog(null)} /> : null}
    </section>
  );
}
