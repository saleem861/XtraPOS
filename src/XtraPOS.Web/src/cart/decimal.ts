const SCALE = 28n;
const FACTOR = 10n ** SCALE;

export function parseDecimal(value: string): bigint {
  const text = value.trim();
  if (!/^-?\d+(\.\d+)?$/.test(text)) {
    throw new Error("القيمة العشرية غير صالحة.");
  }

  const negative = text.startsWith("-");
  const [whole, fraction = ""] = text.replace("-", "").split(".");
  const scaled = BigInt(whole) * FACTOR + BigInt((fraction + "0".repeat(Number(SCALE))).slice(0, Number(SCALE)));
  return negative ? -scaled : scaled;
}

export function formatDecimal(value: bigint): string {
  const negative = value < 0n;
  const absolute = negative ? -value : value;
  const whole = absolute / FACTOR;
  const fraction = (absolute % FACTOR).toString().padStart(Number(SCALE), "0").replace(/0+$/, "");
  const text = fraction.length > 0 ? `${whole}.${fraction}` : `${whole}`;
  return negative ? `-${text}` : text;
}

export function addDecimals(left: string, right: string): string {
  return formatDecimal(parseDecimal(left) + parseDecimal(right));
}

export function multiplyDecimals(left: string, right: string): string {
  return formatDecimal((parseDecimal(left) * parseDecimal(right)) / FACTOR);
}

export function divideDecimals(left: string, right: string): string {
  const divisor = parseDecimal(right);
  if (divisor === 0n) {
    throw new Error("لا يمكن القسمة على صفر.");
  }
  return formatDecimal((parseDecimal(left) * FACTOR) / divisor);
}

const SERVER_LIMIT = 2n ** 96n;

/** أكبر دقة يحملها decimal في الخادم (96 بت وحتى 28 منزلة، والنصف للزوجي)، ليطابق حساب الجهاز حساب المركز رقماً برقم. */
function fitServerDecimal(numerator: bigint, denominator: bigint): string {
  const negative = numerator < 0n !== denominator < 0n;
  const top = numerator < 0n ? -numerator : numerator;
  const bottom = denominator < 0n ? -denominator : denominator;
  for (let places = SCALE; places >= 0n; places -= 1n) {
    const rounded = divideHalfEven(top * 10n ** places, bottom);
    if (rounded < SERVER_LIMIT) {
      const value = rounded * 10n ** (SCALE - places);
      return formatDecimal(negative ? -value : value);
    }
  }
  throw new Error("القيمة العشرية أكبر من المسموح.");
}

function divideHalfEven(top: bigint, bottom: bigint): bigint {
  const whole = top / bottom;
  const twice = (top % bottom) * 2n;
  return twice > bottom || (twice === bottom && whole % 2n === 1n) ? whole + 1n : whole;
}

/** القسمة كما يحسبها الخادم (decimal). */
export function divideAsServer(left: string, right: string): string {
  const divisor = parseDecimal(right);
  if (divisor === 0n) throw new Error("لا يمكن القسمة على صفر.");
  return fitServerDecimal(parseDecimal(left), divisor);
}

/** الضرب كما يحسبه الخادم (decimal). */
export function multiplyAsServer(left: string, right: string): string {
  return fitServerDecimal(parseDecimal(left) * parseDecimal(right), FACTOR * FACTOR);
}

/** تقريب سعر الميزان (LegacyVariableValueV1 في الخادم): لأقرب نصف (النصف للزوجي) ثم إسقاط الكسر. القيمة موجبة. */
export function roundScaleValue(value: string): string {
  return (divideHalfEven(parseDecimal(value) * 2n, FACTOR) / 2n).toString();
}

export function subtractDecimals(left: string, right: string): string {
  return formatDecimal(parseDecimal(left) - parseDecimal(right));
}

export function isPositiveDecimal(value: string): boolean {
  return parseDecimal(value) > 0n;
}

export function isPositiveInteger(value: string): boolean {
  return /^[1-9]\d*$/.test(value.trim());
}

/** عدد صحيح غير الصفر. الكمية السالبة في سطر البيع تعني إرجاع الصنف (مرتجع داخل الفاتورة). */
export function isNonZeroInteger(value: string): boolean {
  return /^-?[1-9]\d*$/.test(value.trim());
}

export function isNonZeroDecimal(value: string): boolean {
  try {
    return parseDecimal(value) !== 0n;
  } catch {
    return false;
  }
}

export function formatPosMoney(value: string): string {
  return roundDecimal(value, 2);
}

export function roundDecimal(value: string, places: number): string {
  const parsed = parseDecimal(value);
  const negative = parsed < 0n;
  const absolute = negative ? -parsed : parsed;
  const shift = 10n ** BigInt(SCALE - BigInt(places));
  const rounded = (absolute + shift / 2n) / shift;
  const placeFactor = 10n ** BigInt(places);
  const whole = rounded / placeFactor;
  const fraction = (rounded % placeFactor).toString().padStart(places, "0").replace(/0+$/, "");
  const text = fraction.length > 0 ? `${whole}.${fraction}` : `${whole}`;
  return negative ? `-${text}` : text;
}

export function decimalEquals(left: string, right: string): boolean {
  return parseDecimal(left) === parseDecimal(right);
}

export function compareDecimals(left: string, right: string): number {
  const difference = parseDecimal(left) - parseDecimal(right);
  if (difference === 0n) return 0;
  return difference > 0n ? 1 : -1;
}
