/**
 * تطبيع البحث بالعربية كما في الخادم (ArabicSearchNormalizer): الهمزات، الياء، الكاف الفارسية، الأرقام العربية،
 * التشكيل والتطويل، والمسافات. الصيغة «المرنة» توحّد التاء المربوطة والهاء في آخر الكلمة.
 */
function digit(char: string): string {
  const code = char.charCodeAt(0);
  if (code >= 0x0660 && code <= 0x0669) return String.fromCharCode(48 + code - 0x0660);
  if (code >= 0x06f0 && code <= 0x06f9) return String.fromCharCode(48 + code - 0x06f0);
  return char;
}

const LETTERS: Record<string, string> = { "أ": "ا", "إ": "ا", "آ": "ا", "ٱ": "ا", "ى": "ي", "ی": "ي", "ک": "ك" };

export function normalizeStrict(value: string | null | undefined): string {
  if (!value || !value.trim()) return "";
  let text = "";
  for (const char of value.trim()) {
    if (char === "\u0640" || /\p{Mn}/u.test(char)) continue;
    const mapped = LETTERS[char] ?? digit(char);
    if (/\s/.test(mapped)) {
      if (text.length > 0 && !text.endsWith(" ")) text += " ";
      continue;
    }
    text += mapped;
  }
  return text.trim();
}

export function normalizeLoose(value: string | null | undefined): string {
  const strict = normalizeStrict(value);
  if (!strict) return "";
  return strict
    .split(" ")
    .map((word) => (word.endsWith("ة") || word.endsWith("ه") ? `${word.slice(0, -1)}ه` : word))
    .join(" ");
}

export function normalizeDigits(value: string | null | undefined): string {
  if (!value || !value.trim()) return "";
  return [...value.trim()].map(digit).join("");
}
