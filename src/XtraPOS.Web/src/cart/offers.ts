import { formatPosMoney, isPositiveDecimal, multiplyAsServer, parseDecimal } from "./decimal";
import type { AppliedOffer, CartDraft, CartLine } from "./model";

/**
 * «العروض والحزم»: نفس خوارزمية الخادم (Offers/BundleOfferRules.cs) رقماً برقم، فالخادم يعيد الحساب عند إتمام البيع.
 * الملف المشترك tests/fixtures/bundle-offers.json يختبر الاثنين معاً؛ أي تعديل هنا يلزمه التعديل نفسه هناك.
 */
export interface OfferItem {
  itemId: string | null;
  itemNumber: string;
  itemName: string | null;
}

export interface OfferComponent {
  quantity: number;
  items: OfferItem[];
}

/** عرض عامل كما تقرأه شاشة البيع. */
export interface SaleOffer {
  offerId: string;
  name: string;
  price: number;
  components: OfferComponent[];
  maxPerSale: number | null;
  startDate: string;
  endDate: string;
}

export interface OfferLine {
  numbers: string[];
  units: string;
  value: string;
  weighed: boolean;
}

export interface OfferResult {
  offers: { offer: SaleOffer; count: number; discount: string; lines: number[] }[];
  /** ما بقي من كل سطر خارج العروض (للتنبيه بالصنف الناقص). */
  left: bigint[];
}

/** ما ينقص الفاتورة لتأخذ عرضاً. addItem: صنف واحد يضيفه البائع بضغطة (null = يختاره بنفسه أو يزنه). */
export interface OfferHint {
  offer: SaleOffer;
  missing: { quantity: string; items: OfferItem[] }[];
  addItem: { itemNumber: string; quantity: number } | null;
}

const UNIT = 10_000n;
const MAX_APPLICATIONS = 1000;

const magnitude = (value: bigint) => (value < 0n ? -value : value);

/** إلى أجزاء من عشرة آلاف، والنصف بعيداً عن الصفر. */
function scale(value: string): bigint {
  const parsed = parseDecimal(value);
  const step = 10n ** 24n;
  const rounded = (magnitude(parsed) + step / 2n) / step;
  return parsed < 0n ? -rounded : rounded;
}

function unscale(value: bigint): string {
  const absolute = magnitude(value);
  const fraction = (absolute % UNIT).toString().padStart(4, "0").replace(/0+$/, "");
  return `${value < 0n ? "-" : ""}${absolute / UNIT}${fraction ? `.${fraction}` : ""}`;
}

/** قسمة موجبة، والنصف للأعلى. */
const divide = (top: bigint, bottom: bigint) => (top * 2n + bottom) / (bottom * 2n);

const same = (left: string, right: string) => left.trim().toLowerCase() === right.trim().toLowerCase();

const matches = (component: OfferComponent, line: OfferLine) =>
  component.items.some((item) => line.numbers.some((number) => same(number, item.itemNumber)));

interface Taken { units: bigint[]; values: bigint[]; total: bigint }

function take(offer: SaleOffer, lines: OfferLine[], units: bigint[], values: bigint[]): Taken | null {
  const leftUnits = [...units];
  const leftValues = [...values];
  for (const component of offer.components) {
    const need = scale(String(component.quantity));
    if (need <= 0n) return null;
    const matching = lines.map((_, index) => index).filter((index) => leftUnits[index]! > 0n && matches(component, lines[index]!));
    const available = matching.reduce((sum, index) => sum + leftUnits[index]!, 0n);
    // الميزان لا يعطي الوزن تماماً: يُقبل نقص حتى 5%.
    const enough = matching.some((index) => lines[index]!.weighed) ? need - need / 20n : need;
    if (available < enough) return null;
    matching.sort((left, right) => {
      const difference = leftValues[right]! * leftUnits[left]! - leftValues[left]! * leftUnits[right]!;
      return difference > 0n ? 1 : difference < 0n ? -1 : left - right;
    });
    let missing = need < available ? need : available;
    for (const index of matching) {
      if (missing === 0n) break;
      const part = missing < leftUnits[index]! ? missing : leftUnits[index]!;
      let value = part === leftUnits[index]! ? leftValues[index]! : divide(leftValues[index]! * part, leftUnits[index]!);
      // ما زاد من الوزن عن العرض يُدفع بسعره بالشيكل الكامل، كتقريب الميزان نفسه (إسقاط الكسر).
      if (lines[index]!.weighed) value = leftValues[index]! - ((leftValues[index]! - value) / UNIT) * UNIT;
      leftUnits[index] = leftUnits[index]! - part;
      leftValues[index] = leftValues[index]! - value;
      missing -= part;
    }
  }
  const takenUnits = units.map((value, index) => value - leftUnits[index]!);
  const takenValues = values.map((value, index) => value - leftValues[index]!);
  const total = takenValues.reduce((sum, value) => sum + value, 0n);
  return total <= 0n ? null : { units: takenUnits, values: takenValues, total };
}

/** الأسطر الموجبة وحدها، ثم أسطر المرتجع وحدها (العدد والخصم سالبان). */
export function evaluateOffers(offers: SaleOffer[], lines: OfferLine[]): OfferResult {
  const ordered = offers.filter((offer) => offer.components.length > 0)
    .sort((left, right) => (left.offerId < right.offerId ? -1 : left.offerId > right.offerId ? 1 : 0));
  const result: OfferResult = { offers: [], left: [] };
  for (const sign of [1n, -1n]) {
    const units = lines.map((line) => { const value = scale(line.units) * sign; return value > 0n ? value : 0n; });
    const values = lines.map((line, index) => { const value = units[index] === 0n ? 0n : scale(line.value) * sign; return value > 0n ? value : 0n; });
    const tallies = new Map<string, { count: number; discount: bigint; lines: Set<number> }>();
    for (let round = 0; round < MAX_APPLICATIONS; round += 1) {
      let best: { offer: SaleOffer; taken: Taken; saving: bigint } | null = null;
      for (const offer of ordered) {
        if (offer.maxPerSale != null && (tallies.get(offer.offerId)?.count ?? 0) >= offer.maxPerSale) continue;
        const taken = take(offer, lines, units, values);
        if (!taken) continue;
        const saving = taken.total - scale(String(offer.price));
        // السعر نفسه (زبون بسعر خاص): يُحسب العرض بخصم صفر، فيدخل في هدف البائع.
        if (saving > (best?.saving ?? -1n)) best = { offer, taken, saving };
      }
      if (!best) break;
      const tally = tallies.get(best.offer.offerId) ?? { count: 0, discount: 0n, lines: new Set<number>() };
      tally.count += 1;
      tally.discount += best.saving;
      for (let index = 0; index < lines.length; index += 1) {
        if (best.taken.units[index] === 0n) continue;
        units[index] = units[index]! - best.taken.units[index]!;
        values[index] = values[index]! - best.taken.values[index]!;
        tally.lines.add(index);
      }
      tallies.set(best.offer.offerId, tally);
    }
    for (const offer of ordered) {
      const tally = tallies.get(offer.offerId);
      if (tally) result.offers.push({ offer, count: tally.count * Number(sign), discount: unscale(tally.discount * sign), lines: [...tally.lines].sort((a, b) => a - b) });
    }
    if (sign === 1n) result.left = units;
  }
  return result;
}

function toOfferLine(line: CartLine): OfferLine {
  // السطر معدّل السعر يدوياً يبقى بسعره: لا يدخل في عرض.
  if (line.priceOverrideMode && line.priceOverrideMode !== "None") return { numbers: [], units: "0", value: "0", weighed: false };
  return line.lineType === "Fixed"
    ? { numbers: [line.itemNumber], units: line.quantity, value: line.lineTotal, weighed: false }
    : {
        numbers: [line.referenceItemNumber, line.stockOwnerItemNumber],
        units: multiplyAsServer(line.projectedStockOwnerQuantity || "0", line.quantity),
        value: line.lineTotal,
        weighed: true,
      };
}

const dayFormat = new Intl.DateTimeFormat("en-CA", { timeZone: "Asia/Hebron", year: "numeric", month: "2-digit", day: "2-digit" });

/** يوم المحل بصيغة yyyy-MM-dd. */
export function shopDay(when: Date): string {
  return dayFormat.format(when);
}

export function runningOffers(offers: SaleOffer[], when: Date): SaleOffer[] {
  const day = shopDay(when);
  return offers.filter((offer) => offer.startDate <= day && offer.endDate >= day);
}

/** يعيد حساب عروض السلة. الأسطر تبقى بسعرها، والخصم يُطرح من الإجمالي (cartTotals). */
export function applyOffers(cart: CartDraft, offers: SaleOffer[], when = new Date()): CartDraft {
  const running = cart.lines.length === 0 ? [] : runningOffers(offers, when);
  if (running.length === 0) return cart.offers?.length ? { ...cart, offers: [] } : cart;
  const applied = evaluateOffers(running, cart.lines.map(toOfferLine)).offers.map((entry): AppliedOffer => ({
    offerId: entry.offer.offerId,
    name: entry.offer.name,
    price: String(entry.offer.price),
    count: entry.count,
    discount: entry.discount,
    lineIds: entry.lines.map((index) => cart.lines[index]!.cartLineId),
  }));
  return applied.length === 0 && !cart.offers?.length ? cart : { ...cart, offers: applied };
}

/**
 * أقرب عرض تنقصه أصناف: عرض الأصناف حين يكتمل جزء منه على الأقل، وعرض الكمية (الثلاثة بعشرة) حين يبدأ.
 * الأقل نقصاً أولاً.
 */
export function offerHint(cart: CartDraft, offers: SaleOffer[], when = new Date()): OfferHint | null {
  if (cart.lines.length === 0) return null;
  const running = runningOffers(offers, when);
  if (running.length === 0) return null;
  const lines = cart.lines.map(toOfferLine);
  const { left, offers: applied } = evaluateOffers(running, lines);
  let best: { hint: OfferHint; score: number } | null = null;
  for (const offer of running) {
    const used = applied.find((entry) => entry.offer.offerId === offer.offerId && entry.count > 0)?.count ?? 0;
    if (offer.maxPerSale != null && used >= offer.maxPerSale) continue;
    const missing: OfferHint["missing"] = [];
    let started = false;
    let missingShare = 0;
    for (const component of offer.components) {
      const need = scale(String(component.quantity));
      const matching = lines.map((_, index) => index).filter((index) => left[index]! > 0n && matches(component, lines[index]!));
      const have = matching.reduce((sum, index) => sum + left[index]!, 0n);
      const weighed = matching.some((index) => lines[index]!.weighed);
      if (have >= (weighed ? need - need / 20n : need)) { started = true; continue; }
      if (offer.components.length === 1 && have * (weighed ? 2n : BigInt(MAX_APPLICATIONS)) >= need) started = true;
      missing.push({ quantity: unscale(need - have), items: component.items });
      missingShare += Number(need - have) / Number(need);
    }
    if (!started || missing.length === 0) continue;
    const only = missing.length === 1 ? missing[0]! : null;
    const whole = only && /^\d{1,2}$/.test(only.quantity) && only.items.length === 1;
    const hint: OfferHint = {
      offer,
      missing,
      addItem: whole ? { itemNumber: only.items[0]!.itemNumber, quantity: Number(only.quantity) } : null,
    };
    if (!best || missingShare < best.score) best = { hint, score: missingShare };
  }
  return best?.hint ?? null;
}

const itemLabel = (item: OfferItem) => item.itemName || item.itemNumber;

/** «1 × فحم كلاسيك»، ولمجموعة أصناف «1 × فحم كلاسيك أو غيره». */
export function componentLabel(component: { quantity: number | string; items: OfferItem[] }): string {
  const first = component.items[0];
  const name = first ? itemLabel(first) : "";
  return `${component.quantity} × ${name}${component.items.length > 1 ? ` (أو ${component.items.length - 1} غيره)` : ""}`;
}

/** جزء «offers» من طلب البيع: ما طبّقته الشاشة، ويتحقق منه الخادم. */
export function offersJson(cart: CartDraft): string {
  if (!cart.offers?.length) return "";
  return `,"offers":[${cart.offers.map((offer) => `{"offerId":"${offer.offerId}","count":${offer.count},"discount":${offer.discount}}`).join(",")}]`;
}

export function offerReceiptLines(cart: CartDraft): { name: string; quantity: string; unitPrice: string; total: string }[] {
  return (cart.offers ?? []).filter((offer) => offer.discount !== "0").map((offer) => ({
    name: `عرض: ${offer.name}`,
    quantity: String(offer.count),
    unitPrice: "",
    total: negated(offer.discount),
  }));
}

/** الخصم كما يظهر على الفاتورة: سالب للبيع، وموجب لمرتجع العرض. */
export function negated(discount: string): string {
  const money = formatPosMoney(discount);
  return money.startsWith("-") ? money.slice(1) : isPositiveDecimal(money) ? `-${money}` : money;
}
