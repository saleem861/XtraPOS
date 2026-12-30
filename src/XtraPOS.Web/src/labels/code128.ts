/** باركود Code 128 لرقم الصنف كنص كما هو (الأصفار في أوله تبقى). دون أي مكتبة خارجية. */
const CODES = ("212222 222122 222221 121223 121322 131222 122213 122312 132212 221213 221312 231212 112232 122132 122231 113222 123122 123221 223211 221132 221231 "
  + "213212 223112 312131 311222 321122 321221 312212 322112 322211 212123 212321 232121 111323 131123 131321 112313 132113 132311 211313 231113 231311 "
  + "112133 112331 132131 113123 113321 133121 313121 211331 231131 213113 213311 213131 311123 311321 331121 312113 312311 332111 314111 221411 431111 "
  + "111224 111422 121124 121421 141122 141221 112214 112412 122114 122411 142112 142211 241211 221114 413111 241112 134111 111242 121142 121241 114212 "
  + "124112 124211 411212 421112 421211 212141 214121 412121 111143 111341 131141 114113 114311 411113 411311 113141 114131 311141 411131 211412 211214 "
  + "211232 2331112").split(" ");

const START_B = 104;
const START_C = 105;
const TO_B = 100;
const TO_C = 99;
const STOP = 106;

/** الهامش الأبيض المطلوب حول الباركود من كل جهة، بعرض الخط الأرفع. */
export const QUIET = 10;

/** سبب عدم صلاحية الرقم للباركود، أو null. */
export function codeProblem(text: string): string | null {
  if (!text) return "الصنف بلا رقم.";
  if (!/^[\x20-\x7e]+$/.test(text)) return "الرقم فيه حروف عربية أو رموز لا يقبلها الباركود.";
  return text.length > 40 ? "الرقم أطول من أن يُطبع باركوداً." : null;
}

/** رموز الأرقام المتتالية تُكتب زوجاً زوجاً (C) إن كان ذلك أقصر، والباقي حرفاً حرفاً (B). */
function values(text: string): number[] {
  const result: number[] = [];
  let mode: "B" | "C" | "" = "";
  let index = 0;
  while (index < text.length) {
    const digits = /^\d*/.exec(text.slice(index))![0].length;
    const atEdge = index === 0 || index + digits === text.length;
    const useC = digits >= (atEdge ? 4 : 6) || (digits === text.length && digits === 2);
    if (useC) {
      let count = digits;
      // عدد فردي من الأرقام: الأول بالوضع B، والباقي أزواج.
      if (count % 2 === 1) {
        if (mode !== "B") { result.push(mode ? TO_B : START_B); mode = "B"; }
        result.push(text.charCodeAt(index) - 32);
        index += 1;
        count -= 1;
      }
      result.push(mode ? TO_C : START_C);
      mode = "C";
      for (; count > 0; count -= 2, index += 2) result.push(Number(text.slice(index, index + 2)));
      continue;
    }
    if (mode !== "B") { result.push(mode ? TO_B : START_B); mode = "B"; }
    for (let left = Math.max(1, digits); left > 0; left -= 1, index += 1) result.push(text.charCodeAt(index) - 32);
  }
  return result;
}

/** عرض الخطوط والفراغات بالتناوب (يبدأ بخط)، بوحدة الخط الأرفع. */
export function code128(text: string): string {
  const problem = codeProblem(text);
  if (problem) throw new Error(problem);
  const codes = values(text);
  const checksum = codes.reduce((sum, code, index) => sum + code * (index || 1), 0) % 103;
  return [...codes, checksum, STOP].map((code) => CODES[code]).join("");
}

export const moduleCount = (bars: string) => [...bars].reduce((sum, width) => sum + Number(width), 0);
