import { DEALER_CODE, LADDER, priceLadder, RETAIL_CODE, roundHalf } from "./itemCreate";

// تسعير الوحدات المرتبطة: التكلفة يعدّلها الخادم وحده، والسعر يُقترح هنا ويؤكده المستخدم.

export interface UnitPrice {
  priceCode: string;
  price: number;
}

export interface LinkedUnit {
  itemId: string;
  itemNumber: string;
  itemName: string;
  /** عدد الحبات (أصغر وحدة) في هذه الوحدة. */
  pieces: number;
  isActive: boolean;
  unitCost?: number | null;
  prices: UnitPrice[];
}

export interface PricePoint {
  cost: number | null;
  dealer: number | null;
  retail: number | null;
}

export interface UnitSuggestion {
  unit: LinkedUnit;
  dealer: number | null;
  retail: number | null;
  /** المقترح يختلف عن السعر الحالي: يُحدَّد للحفظ تلقائياً. */
  changed: boolean;
}

export function priceOf(unit: LinkedUnit, code: string): number | null {
  return unit.prices.find((price) => price.priceCode === code)?.price ?? null;
}

const differs = (a: number | null, b: number | null) => a === null || b === null ? a !== b : Math.abs(a - b) > 1e-9;

export function hasPricingChange(before: PricePoint, after: PricePoint): boolean {
  return differs(before.dealer, after.dealer) || differs(before.retail, after.retail) || (after.cost !== null && differs(before.cost, after.cost));
}

/** أقرب نصف كبقية الأسعار؛ والسعر الصغير الذي يصير صفراً يبقى بخانتين. */
function tidy(value: number): number {
  return roundHalf(value) || Math.round(value * 100) / 100;
}

/**
 * السعر المقترح لكل وحدة = سعرها الحالي بنفس نسبة تغيّر سعر الصنف المعدَّل، فيبقى خصم الكرتونة محفوظاً.
 * وحدة بلا سعر: من سعر الصنف حسب عدد الحبات. تغيّرت التكلفة وحدها: ترتفع الأسعار (ومنها الصنف نفسه)
 * بنسبة ارتفاع التكلفة، ولا يُقترح خفض عند انخفاضها.
 */
export function suggestPrices(units: LinkedUnit[], editedId: string, before: PricePoint, after: PricePoint): UnitSuggestion[] {
  const edited = units.find((unit) => unit.itemId === editedId);
  if (!edited) return [];
  const pricesChanged = differs(before.dealer, after.dealer) || differs(before.retail, after.retail);
  const costRatio = !pricesChanged && before.cost && after.cost && after.cost > before.cost ? after.cost / before.cost : 1;
  const suggest = (unit: LinkedUnit, code: string, was: number | null, now: number | null): number | null => {
    const current = priceOf(unit, code);
    if (current) {
      const ratio = pricesChanged ? (was && now ? now / was : 1) : costRatio;
      return Math.abs(ratio - 1) < 1e-9 ? current : tidy(current * ratio);
    }
    return now ? tidy(now * costRatio * unit.pieces / edited.pieces) : current;
  };
  return units
    .filter((unit) => !pricesChanged || unit.itemId !== editedId)
    .map((unit) => {
      const dealer = suggest(unit, DEALER_CODE, before.dealer, after.dealer);
      const retail = suggest(unit, RETAIL_CODE, before.retail, after.retail);
      return { unit, dealer, retail, changed: differs(dealer, priceOf(unit, DEALER_CODE)) || differs(retail, priceOf(unit, RETAIL_CODE)) };
    });
}

/**
 * كل أسعار الوحدة بعد تغيير الجملة والعادي: السلّم يُحسب منهما، والسعر الذي كان معدَّلاً يدوياً
 * يتحرك بنسبة تغيّر العادي بدل أن يُستبدل.
 */
export function unitPrices(unit: LinkedUnit, dealer: number | null, retail: number, codes: ReadonlySet<string>): UnitPrice[] {
  const oldRetail = priceOf(unit, RETAIL_CODE);
  const oldLadder = priceLadder(priceOf(unit, DEALER_CODE), oldRetail);
  const ladder = priceLadder(dealer, retail);
  const result: UnitPrice[] = [{ priceCode: RETAIL_CODE, price: retail }];
  if (dealer !== null && codes.has(DEALER_CODE)) result.push({ priceCode: DEALER_CODE, price: dealer });
  for (const { code } of LADDER) {
    if (!codes.has(code)) continue;
    const stored = priceOf(unit, code);
    const manual = stored !== null && (!oldLadder || differs(oldLadder[code], stored));
    const price = manual ? (oldRetail && differs(oldRetail, retail) ? tidy(stored * retail / oldRetail) : stored) : ladder?.[code] ?? null;
    if (price !== null) result.push({ priceCode: code, price });
  }
  return result;
}

export interface UnitPricePair {
  itemId: string;
  pieces: number;
  cost: number | null;
  dealer: number | null;
  retail: number | null;
}

/** تنبيهات لا تمنع الحفظ: أقل من التكلفة، والعبوة أغلى من شراء وحداتها الأصغر منفردة. */
export function priceWarnings(row: UnitPricePair, all: UnitPricePair[]): { tone: "danger" | "warning"; text: string }[] {
  const warnings: { tone: "danger" | "warning"; text: string }[] = [];
  if (row.cost && row.retail !== null && row.retail < row.cost) warnings.push({ tone: "danger", text: "العادي أقل من التكلفة" });
  if (row.cost && row.dealer !== null && row.dealer < row.cost) warnings.push({ tone: "danger", text: "الجملة أقل من التكلفة" });
  const smaller = all.filter((other) => other.itemId !== row.itemId && other.pieces < row.pieces);
  const dearer = (key: "dealer" | "retail") => smaller.some((other) => {
    const own = row[key];
    const single = other[key];
    return own !== null && !!single && own > single * row.pieces / other.pieces + 1e-9;
  });
  if (dearer("retail")) warnings.push({ tone: "warning", text: "العادي أغلى من شراء وحداتها منفردة" });
  if (dearer("dealer")) warnings.push({ tone: "warning", text: "الجملة أغلى من شراء وحداتها منفردة" });
  return warnings;
}
