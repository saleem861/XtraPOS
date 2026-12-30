import type { LabelItem } from "../api/labels";

export const MAX_PER_ITEM = 999;
export const MAX_LABELS = 5000;
/** فوق هذا العدد نسأل قبل الإرسال. */
export const ASK_ABOVE = 300;

export interface LabelRow extends LabelItem {
  count: number;
  source: string;
}

export const MANUAL = "كمية يدوية";
export const clamp = (count: number) => Math.min(MAX_PER_ITEM, Math.max(1, Math.floor(count)));

export const labelsText = (count: number) => (count === 1 ? "ملصق واحد" : count === 2 ? "ملصقان" : count <= 10 ? `${count} ملصقات` : `${count} ملصقاً`);
export const itemsText = (count: number) => (count === 1 ? "صنف واحد" : count === 2 ? "صنفان" : count <= 10 ? `${count} أصناف` : `${count} صنفاً`);
export const sheetsText = (count: number) => (count === 1 ? "ورقة واحدة" : count === 2 ? "ورقتان" : count <= 10 ? `${count} أوراق` : `${count} ورقة`);
export const lineText = (count: number) => (count === 1 ? "صف واحد من الرول" : count === 2 ? "صفان من الرول" : count <= 10 ? `${count} صفوف من الرول` : `${count} صفاً من الرول`);

export const newRow = (item: LabelItem): LabelRow =>
  item.supplyCount ? { ...item, count: clamp(item.supplyCount), source: "الكمية من آخر توريد" } : { ...item, count: 1, source: "لا توريد سابق" };

/** إضافة صنف موجود في القائمة تزيد عدده واحداً، ولا تكرره. */
export function addItem(rows: LabelRow[], item: LabelItem): LabelRow[] {
  if (!rows.some((row) => row.itemId === item.itemId)) return [newRow(item), ...rows];
  return rows.map((row) => row.itemId === item.itemId ? { ...row, ...item, count: clamp(row.count + 1), source: MANUAL } : row);
}
