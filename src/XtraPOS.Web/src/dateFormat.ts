/**
 * صيغة التاريخ الموحّدة في كل النظام (المالك 4 ديسمبر): dd/mm/yyyy، والوقت 24 ساعة HH:mm،
 * بأرقام لاتينية دائماً مهما كانت لغة المتصفح.
 */

const pad = (value: number) => String(value).padStart(2, "0");

function toDate(value: string | number | Date | null | undefined): Date | null {
  if (value === null || value === undefined || value === "") return null;
  if (typeof value === "string" && /^\d{4}-\d{2}-\d{2}$/.test(value)) {
    // تاريخ بلا وقت (yyyy-mm-dd): يُقرأ يوماً محلياً، لا منتصف ليل UTC.
    const [year, month, day] = value.split("-").map(Number);
    return new Date(year, month - 1, day);
  }
  const date = value instanceof Date ? value : new Date(value);
  return Number.isNaN(date.getTime()) ? null : date;
}

/** dd/mm/yyyy، أو «—» إن لم يوجد تاريخ صالح. */
export function formatDate(value: string | number | Date | null | undefined): string {
  const date = toDate(value);
  if (!date) return "—";
  return `${pad(date.getDate())}/${pad(date.getMonth() + 1)}/${date.getFullYear()}`;
}

/** HH:mm بنظام 24 ساعة. */
export function formatTime(value: string | number | Date | null | undefined): string {
  const date = toDate(value);
  if (!date) return "—";
  return `${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

/** dd/mm/yyyy HH:mm. */
export function formatDateTime(value: string | number | Date | null | undefined): string {
  const date = toDate(value);
  if (!date) return "—";
  return `${formatDate(date)} ${formatTime(date)}`;
}

/** قيمة خانة التاريخ (yyyy-mm-dd) معروضة dd/mm/yyyy؛ الفارغ يبقى فارغاً. */
export function displayIsoDate(value: string | null | undefined): string {
  return value && /^\d{4}-\d{2}-\d{2}$/.test(value) ? formatDate(value) : "";
}

/** «2026-12-17» ← «17/12» لسطر ملخّص الفلاتر على الموبايل. */
export function shortDate(value: string): string {
  const [, month, day] = value.split("-");
  return day && month ? `${day}/${month}` : "…";
}

/** الفترة المعروضة بكلمات قصيرة: «اليوم» أو «01/12 – 17/12» أو «كل الفترات». */
export function periodText(from: string, to: string, today: string): string {
  if (!from && !to) return "كل الفترات";
  if (from === to) return from === today ? "اليوم" : shortDate(from);
  return `${from ? shortDate(from) : "البداية"} – ${to ? shortDate(to) : "اليوم"}`;
}
