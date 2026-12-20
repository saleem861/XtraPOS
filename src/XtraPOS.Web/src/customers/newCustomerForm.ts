export const defaultCallingCode = "972";
export const secondCallingCode = "970";

export const fallbackCallingCodes: CallingCodeOption[] = [
  { code: defaultCallingCode, name: "إسرائيل" },
  { code: secondCallingCode, name: "فلسطين" },
];

export function displayCallingCode(code: string): string {
  const digits = code.replace(/^\+/, "");
  return `+${digits}`;
}

export function normalizeCallingCodes(countries: CallingCodeOption[]): CallingCodeOption[] {
  const seen = new Set<string>();
  const unique: CallingCodeOption[] = [];
  for (const country of countries) {
    const code = country.code.replace(/^\+/, "");
    const key = `${code}|${country.name}`;
    if (!code || seen.has(key)) continue;
    seen.add(key);
    unique.push({ code, name: country.name });
  }
  for (const fallback of fallbackCallingCodes) {
    if (!unique.some((country) => country.code === fallback.code)) unique.push(fallback);
  }
  return orderCallingCodes(unique);
}

export const destinationSendError = "تعذر إرسال رمز التحقق إلى رقم الهاتف.";

export function prefixRetryAllowed(countryCode: string, errorMessage: string, usedFallback: boolean): boolean {
  if (usedFallback || !alternatePalestinianPrefix(countryCode)) return false;
  return errorMessage === destinationSendError;
}

export function whatsAppSendError(errorMessage: string): string {
  if (errorMessage.includes("WHATSAPP_NOT_CONFIGURED") || errorMessage.includes("غير مهيأة")) return "خدمة التحقق عبر الرسائل غير مهيأة بعد.";
  return errorMessage || "تعذر إرسال رمز التحقق. حاول مرة أخرى.";
}

const regionalCallingCodes = ["962", "966", "971", "20", "961", "963", "964", "965", "968", "974", "973"];

export interface CallingCodeOption {
  code: string;
  name: string;
}

export function whatsAppLocalFromCustomerNumber(customerNumber: string): string {
  const digits = customerNumber.replace(/\D/g, "");
  return digits.startsWith("0") ? digits.slice(1) : digits;
}

export const otpCodeLength = 4;

/**
 * التحقق برسالة نصية (OTP) في إضافة/تعديل زبون: مخفي بطلب المالك (20 ديسمبر 2026).
 * الكود باقٍ كما هو؛ لإرجاعه اجعل القيمة true.
 */
export const phoneOtpEnabled = false;

/** أنواع الزبائن من أقل خصم لأعلى خصم (ترتيب المالك، 16 ديسمبر): عادي، مميز، برونزي، فضي، ذهبي، مستهلك كبير، محل تجاري. */
export const customerTypeOrder = ["عادي", "زبون مميز", "برونزي", "فضي", "ذهبي", "مستهلك كبير", "محل تجاري"] as const;

/** رموز التسعيرة بنفس الترتيب (أقل خصم أولاً) مع أسمائها العربية. */
const priceTierNames: { codes: string[]; name: string }[] = [
  { codes: ["Price0"], name: "عادي" },
  { codes: ["SpecialCustomer", "SpecialCustomerPrice"], name: "زبون مميز" },
  { codes: ["Price3"], name: "برونزي" },
  { codes: ["Price2"], name: "فضي" },
  { codes: ["Price1"], name: "ذهبي" },
  { codes: ["MajorCustomer", "MajorCustomerPrice"], name: "مستهلك كبير" },
  { codes: ["Dealer", "DealerPrice"], name: "محل تجاري" },
];

function priceTierIndex(code: string | null | undefined): number {
  const text = (code ?? "").trim();
  if (!text) return -1;
  return priceTierNames.findIndex((tier) => tier.codes.some((known) => known.localeCompare(text, undefined, { sensitivity: "accent" }) === 0));
}

/** اسم التسعيرة بالعربية: الاسم المعروف للرمز، وإلا اسمها المخزّن إن كان غير الرمز، وإلا الرمز نفسه. */
export function priceTypeArabicName(code: string | null | undefined, storedName?: string | null): string {
  const index = priceTierIndex(code);
  if (index >= 0) return priceTierNames[index].name;
  const name = (storedName ?? "").trim();
  if (name && name !== code) return name;
  return (code ?? "").trim();
}

/** يرتّب أنواع التسعيرة من أقل خصم لأعلى خصم؛ غير المعروفة في الآخر بترتيبها الأصلي. */
export function orderPriceTypes<T extends { priceCode: string }>(rows: T[]): T[] {
  const rank = (row: T) => {
    const index = priceTierIndex(row.priceCode);
    return index >= 0 ? index : priceTierNames.length;
  };
  return rows.map((row, position) => ({ row, position }))
    .sort((a, b) => rank(a.row) - rank(b.row) || a.position - b.position)
    .map((entry) => entry.row);
}

/** يرتّب أنواع الزبائن بترتيب customerTypeOrder؛ غير المعروفة في الآخر بترتيبها الأصلي. */
export function orderCustomerTypes<T extends { name: string }>(rows: T[]): T[] {
  const order = customerTypeOrder as readonly string[];
  const rank = (row: T) => {
    const index = order.indexOf(row.name.trim());
    return index >= 0 ? index : order.length;
  };
  return rows.map((row, position) => ({ row, position }))
    .sort((a, b) => rank(a.row) - rank(b.row) || a.position - b.position)
    .map((entry) => entry.row);
}

const customerTypeDefaults: Record<string, { priceCodes: string[]; discount: number }> = {
  "عادي": { priceCodes: ["Price0"], discount: 0 },
  "برونزي": { priceCodes: ["Price3"], discount: 12 },
  "فضي": { priceCodes: ["Price2"], discount: 18 },
  "ذهبي": { priceCodes: ["Price1"], discount: 22 },
  "محل تجاري": { priceCodes: ["Dealer", "DealerPrice"], discount: 31.81818 },
  "زبون مميز": { priceCodes: ["SpecialCustomer", "SpecialCustomerPrice"], discount: 10 },
  "مستهلك كبير": { priceCodes: ["MajorCustomer", "MajorCustomerPrice"], discount: 26.2626 },
};

/** ترتيب Enter بترتيب الخانات على الشاشة (م2، 8 ديسمبر). */
export const customerEnterOrder = [
  "customer-number", "customer-name", "customer-phone", "customer-country",
  "customer-type", "customer-price", "customer-discount", "customer-notes",
  "credit-limit", "credit-days",
  "send-code", "otp-0", "verify-code", "save-customer",
] as const;

const verificationSteps = new Set<string>(["send-code", "otp-0", "verify-code"]);

export function usesDesktopCustomerKeyboard(): boolean {
  if (typeof window.matchMedia !== "function") return false;
  return window.matchMedia("(pointer: fine) and (hover: hover)").matches;
}

export function customerTypeDefault(name: string, priceTypes: { priceTypeId: string; priceCode: string }[]): { priceTypeId: string; discount: string } | null {
  const spec = customerTypeDefaults[name];
  if (!spec) return null;
  const match = priceTypes.find((price) => spec.priceCodes.some((code) => price.priceCode.localeCompare(code, undefined, { sensitivity: "accent" }) === 0));
  if (!match) return null;
  return { priceTypeId: match.priceTypeId, discount: String(spec.discount) };
}

/**
 * الخانة التالية بعد Enter: تتخطّى ما لا يُتاح (معطّل أو مخفي)، وتتخطّى خطوات التحقق
 * إن لم يلزم التحقق، فتنتقل مباشرة إلى الحفظ.
 */
export function nextCustomerField(
  current: string,
  available: (id: string) => boolean = () => true,
  verificationNeeded = true,
): string | null {
  const index = customerEnterOrder.indexOf(current as typeof customerEnterOrder[number]);
  for (let next = index + 1; next < customerEnterOrder.length; next += 1) {
    const id = customerEnterOrder[next];
    if (!verificationNeeded && verificationSteps.has(id)) continue;
    if (available(id)) return id;
  }
  return null;
}

export function exceptionalPriceSummary(rows: { itemName: string; specialPrice: number; isActive: boolean }[]): string {
  const active = rows.filter((row) => row.isActive);
  if (active.length === 0) return "لا توجد أسعار استثنائية لهذا الزبون";
  return active.map((row) => `${row.itemName} (${row.specialPrice.toFixed(2)})`).join("، ");
}

export function destinationE164(countryCode: string, localNumber: string): string {
  const local = localNumber.replace(/\D/g, "").replace(/^0+/, "");
  return local ? `+${countryCode}${local}` : "";
}

export function orderCallingCodes(countries: CallingCodeOption[]): CallingCodeOption[] {
  const rank = (code: string) => {
    if (code === defaultCallingCode) return 0;
    if (code === secondCallingCode) return 1;
    const regional = regionalCallingCodes.indexOf(code);
    return regional === -1 ? 100 : 10 + regional;
  };
  return [...countries].sort((left, right) => rank(left.code) - rank(right.code) || left.name.localeCompare(right.name, "ar"));
}

export function alternatePalestinianPrefix(countryCode: string): string | null {
  if (countryCode === "972") return "970";
  if (countryCode === "970") return "972";
  return null;
}

export function splitPastedCallingCode(input: string, countries: CallingCodeOption[]): { countryCode: string; localNumber: string } | null {
  const trimmed = input.trim();
  if (!trimmed.startsWith("+") && !trimmed.startsWith("00")) return null;
  const digits = trimmed.replace(/\D/g, "").replace(/^00/, "");
  const match = [...countries].sort((left, right) => right.code.length - left.code.length).find((country) => digits.startsWith(country.code));
  if (!match) return null;
  return { countryCode: match.code, localNumber: digits.slice(match.code.length).replace(/^0+/, "") };
}

export function canSaveCustomer(input: {
  verifiedDestination: string | null;
  originalDestination?: string | null;
  countryCode: string;
  whatsAppLocal: string;
  name: string;
  classificationId: string;
  priceTypeId: string;
  passkeyVerified?: boolean;
  skipElectronicId?: boolean;
  membershipVerified?: boolean;
}): boolean {
  const destination = destinationE164(input.countryCode, input.whatsAppLocal);
  const unchanged = input.originalDestination != null && input.originalDestination === destination;
  const verified = Boolean(input.verifiedDestination) && input.verifiedDestination === destination;
  return Boolean(
    (unchanged || verified || input.passkeyVerified || input.skipElectronicId || input.membershipVerified)
    && input.name?.trim()
    && input.classificationId
    && input.priceTypeId,
  );
}

export function customerSaveConfirmed(
  sent: { name: string; notes?: string; variableValueDiscountPercent?: number; priceTypeId?: string },
  saved: { name?: string | null; notes?: string | null; variableValueDiscountPercent?: number | string | null; priceTypeId?: string | null; priceCode?: string | null },
  selectedPriceCode?: string | null,
): boolean {
  if ((saved.name ?? "").trim() !== sent.name.trim()) return false;
  if (saved.notes != null && saved.notes.trim() !== (sent.notes ?? "").trim()) return false;
  if (saved.notes === null && (sent.notes ?? "").trim() !== "") return false;
  if (saved.variableValueDiscountPercent != null && saved.variableValueDiscountPercent !== "") {
    const discount = Number(saved.variableValueDiscountPercent);
    if (!Number.isFinite(discount) || Math.abs(discount - (sent.variableValueDiscountPercent ?? 0)) > 0.0001) return false;
  }
  if (saved.priceTypeId && sent.priceTypeId && saved.priceTypeId !== sent.priceTypeId) {
    const sameCode = Boolean(selectedPriceCode) && saved.priceCode != null && saved.priceCode.localeCompare(selectedPriceCode ?? "", undefined, { sensitivity: "accent" }) === 0;
    if (!sameCode) return false;
  }
  if (selectedPriceCode && saved.priceCode && saved.priceCode.localeCompare(selectedPriceCode, undefined, { sensitivity: "accent" }) !== 0) return false;
  return true;
}
