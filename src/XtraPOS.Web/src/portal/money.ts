const symbols: Record<string, { ar: string; en: string }> = {
  ILS: { ar: "شيكل", en: "ILS" },
  USD: { ar: "دولار", en: "USD" },
  JOD: { ar: "دينار", en: "JOD" },
};

/** المبلغ بأصغر وحدة (1/100) ← نص للعرض. لا حساب أسعار في المتصفح. */
export function money(minor: number, currency: string, language: "ar" | "en" = "ar"): string {
  const whole = Math.trunc(Math.abs(minor) / 100).toString().replace(/\B(?=(\d{3})+(?!\d))/g, ",");
  const cents = Math.abs(minor) % 100;
  const amount = `${minor < 0 ? "-" : ""}${whole}${cents ? "." + String(cents).padStart(2, "0") : ""}`;
  return `${amount} ${symbols[currency]?.[language] ?? currency}`;
}

/** ما كتبه المالك في خانة السعر ← أصغر وحدة، أو null إن لم يكن رقماً بخانتين عشريتين على الأكثر. */
export function toMinor(value: string): number | null {
  const text = value.trim().replace(/[٠-٩]/g, (digit) => String("٠١٢٣٤٥٦٧٨٩".indexOf(digit))).replace(/,/g, "");
  if (!/^\d{1,7}(\.\d{1,2})?$/.test(text)) return null;
  const [whole, cents = ""] = text.split(".");
  return Number(whole) * 100 + Number(cents.padEnd(2, "0"));
}

export const fromMinor = (minor: number): string => (minor % 100 ? (minor / 100).toFixed(2) : String(minor / 100));
