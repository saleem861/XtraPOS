// «بطاقة العضوية في المحفظة» (18 ديسمبر 2026). رقم البطاقة 16 رقماً: 9944 + 11 رقماً + رقم تحقق Luhn.
// لا يوجد باركود صنف بهذه الصيغة، فإذا مُسحت البطاقة في خانة رقم الصنف تُعامل كزبون لا كصنف.
// المطابق في الخادم: MembershipWalletCard.cs.
export const walletCardPrefix = "9944";
// الرمز المتغير من بطاقة فُتحت بالبصمة (صالح دقيقة ولمسح واحد): الصيغة نفسها ببادئة 9945. المطابق: MembershipLiveCode.
export const walletLiveCodePrefix = "9945";
export const walletCardLength = 16;
// الرمز الموقّع (يتحقق منه جهاز الفرع بلا شبكة): 34 رقماً ببادئة 9946. المطابق: MembershipSignedCode.
export const walletSignedCodePrefix = "9946";
export const walletSignedCodeLength = 34;
// الرمز الذي يولّده هاتف الزبون بلا إنترنت (بمفتاح بطاقته): الصيغة نفسها ببادئة 9947. المطابق: MembershipSignedCode.OfflinePrefix.
export const walletOfflineCodePrefix = "9947";

const arabicDigits = "٠١٢٣٤٥٦٧٨٩";
const persianDigits = "۰۱۲۳۴۵۶۷۸۹";

function checkDigit(payload: string) {
  let sum = 0;
  let doubled = true;
  for (let index = payload.length - 1; index >= 0; index -= 1) {
    let digit = payload.charCodeAt(index) - 48;
    if (doubled) {
      digit *= 2;
      if (digit > 9) digit -= 9;
    }
    sum += digit;
    doubled = !doubled;
  }
  return String((10 - (sum % 10)) % 10);
}

/** رقم البطاقة أو رمزها المتغير من نص ممسوح أو مكتوب (فراغات وأرقام عربية مقبولة)، أو "" إن لم يكن بطاقة. */
export function walletCardNumber(scanned: string | null | undefined) {
  let digits = "";
  for (const item of (scanned ?? "").trim()) {
    if (item === " " || item === "-") continue;
    const arabic = arabicDigits.indexOf(item);
    const persian = persianDigits.indexOf(item);
    if (item >= "0" && item <= "9") digits += item;
    else if (arabic >= 0) digits += String(arabic);
    else if (persian >= 0) digits += String(persian);
    else return "";
  }
  if (digits.length === walletSignedCodeLength && (digits.startsWith(walletSignedCodePrefix) || digits.startsWith(walletOfflineCodePrefix))) return digits;
  if (digits.length !== walletCardLength || !(digits.startsWith(walletCardPrefix) || digits.startsWith(walletLiveCodePrefix))) return "";
  return checkDigit(digits.slice(0, -1)) === digits.slice(-1) ? digits : "";
}

/** رابط صفحة «بطاقة المحفظة» لرمز نقطة البيع نفسه. */
export function walletCardUrl(counterPage: string) {
  return counterPage.replace("/membership/counter/", "/membership/card/");
}

/** رابط البطاقة مع ختم الدقيقة الذي يصدره الموقع (19 ديسمبر 2026)؛ بلا ختم يبقى الرابط كما هو. */
export function stampedCardUrl(cardUrl: string, stamp: string | null | undefined) {
  return stamp ? `${cardUrl}?s=${encodeURIComponent(stamp)}` : cardUrl;
}

// Code 128 (المجموعة C: كل رمز رقمان). أعرض الخطوط والفراغات لكل رمز، من جدول المعيار.
const patterns = [
  "212222", "222122", "222221", "121223", "121322", "131222", "122213", "122312", "132212", "221213",
  "221312", "231212", "112232", "122132", "122231", "113222", "123122", "123221", "223211", "221132",
  "221231", "213212", "223112", "312131", "311222", "321122", "321221", "312212", "322112", "322211",
  "212123", "212321", "232121", "111323", "131123", "131321", "112313", "132113", "132311", "211313",
  "231113", "231311", "112133", "112331", "132131", "113123", "113321", "133121", "313121", "211331",
  "231131", "213113", "213311", "213131", "311123", "311321", "331121", "312113", "312311", "332111",
  "314111", "221411", "431111", "111224", "111422", "121124", "121421", "141122", "141221", "112214",
  "112412", "122114", "122411", "142112", "142211", "241211", "221114", "413111", "241112", "134111",
  "111242", "121142", "121241", "114212", "124112", "124211", "411212", "421112", "421211", "212141",
  "214121", "412121", "111143", "111341", "131141", "114113", "114311", "411113", "411311", "113141",
  "114131", "311141", "411131", "211412", "211214", "211232", "2331112",
];
const startC = 105;
const stop = 106;

/** رموز Code 128-C لنص من أرقام بعدد زوجي: البداية، الأزواج، رقم التحقق، النهاية. */
export function code128Symbols(digits: string) {
  if (!/^(\d\d)+$/.test(digits)) return [];
  const values = [startC];
  for (let index = 0; index < digits.length; index += 2) values.push(Number(digits.slice(index, index + 2)));
  const check = values.reduce((sum, value, index) => sum + value * Math.max(index, 1), 0) % 103;
  return [...values, check, stop];
}

/** مستطيلات الخطوط السوداء (بوحدات الباركود) والعرض الكلي، لرسمها SVG. */
export function code128Bars(digits: string) {
  const bars: { x: number; width: number }[] = [];
  let x = 0;
  for (const symbol of code128Symbols(digits)) {
    const widths = patterns[symbol];
    for (let index = 0; index < widths.length; index += 1) {
      const width = Number(widths[index]);
      if (index % 2 === 0) bars.push({ x, width });
      x += width;
    }
  }
  return { bars, width: x };
}

export function spacedCardNumber(number: string) {
  return number.replace(/(\d{4})(?=\d)/g, "$1 ");
}

/** لون النص فوق خلفية البطاقة: أبيض على الغامق وغامق على الفاتح. */
export function readableOn(background: string) {
  const match = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(background.trim());
  if (!match) return "#ffffff";
  const [red, green, blue] = match.slice(1).map((part) => parseInt(part, 16));
  return (0.299 * red + 0.587 * green + 0.114 * blue) / 255 > 0.6 ? "#14181f" : "#ffffff";
}

/** الاسم والجوال من وصف بطاقة غير مربوطة («بطاقة محفظة · الاسم · الجوال · …1234») لتعبئة شاشة زبون جديد. */
export function walletAccountParts(account: string | null | undefined) {
  const parts = (account ?? "").split(" · ").map((part) => part.trim());
  if ((parts[0] !== "بطاقة عضوية" && parts[0] !== "بطاقة محفظة") || parts.length < 3) return null;
  const middle = parts.slice(1, -1);
  const phone = middle.length > 1 && /^\+?\d{7,15}$/.test(middle[middle.length - 1]) ? middle[middle.length - 1] : "";
  const name = (phone ? middle.slice(0, -1) : middle).join(" · ");
  return name ? { name, phone } : null;
}
