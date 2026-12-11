export interface LoginEmployee {
  number: string;
  name: string;
}

/** يقبل فقط قائمة صحيحة من الخادم، ويتجاهل غيرها (خادم قديم أو خطأ). */
export function asLoginEmployees(value: unknown): LoginEmployee[] {
  if (!Array.isArray(value)) return [];
  return value
    .filter((item): item is { number: unknown; name: unknown } => typeof item === "object" && item !== null)
    .filter((item) => typeof item.number === "string" && item.number.trim().length > 0)
    .map((item) => ({ number: String(item.number).trim(), name: typeof item.name === "string" ? item.name.trim() : "" }));
}

function fold(value: string) {
  return value
    .trim()
    .toLowerCase()
    .replace(/[إأآا]/g, "ا")
    .replace(/ى/g, "ي")
    .replace(/ة/g, "ه")
    .replace(/\s+/g, " ");
}

/**
 * اقتراحات حقل رقم الموظف: من يبدأ رقمه بما كُتب أولاً، ثم من يحتوي اسمه عليه.
 * عند حقل فارغ تظهر القائمة كلها كقائمة النظام القديم.
 */
export function suggestEmployees(employees: LoginEmployee[], typed: string, limit = 8): LoginEmployee[] {
  const query = fold(typed);
  if (!query) return employees.slice(0, limit);
  const byNumber = employees.filter((item) => item.number.toLowerCase().startsWith(query));
  const byName = employees.filter((item) => !byNumber.includes(item) && fold(item.name).includes(query));
  return [...byNumber, ...byName].slice(0, limit);
}

/** الموظف الذي يطابق رقمه ما كُتب تماماً، لعرض اسمه تحت الحقل. */
export function exactEmployee(employees: LoginEmployee[], typed: string): LoginEmployee | undefined {
  const value = typed.trim();
  return value ? employees.find((item) => item.number === value) : undefined;
}
