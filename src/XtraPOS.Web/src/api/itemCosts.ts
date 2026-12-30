import type { DeviceSession } from "../types/setup";
import { deviceHeaders, SetupClientError } from "./client";
import { round4, type PaymentMethod, type PurchaseItemInfo } from "./purchases";

export interface CostItem {
  /** فارغ: صنف من النظام القديم غير موجود في جدول الأصناف، ويُعرف برقمه. */
  itemId: string | null;
  itemNumber: string;
  itemName: string;
  isActive: boolean;
}

/** سطر توريد: الكمية والتكلفة بوحدة الصنف المطلوب، و«bought» كما كُتبت في الفاتورة. */
export interface CostRow {
  lineId: string;
  invoiceId: string;
  invoiceNumber: number;
  supplierInvoiceNumber: string | null;
  supplierName: string;
  invoiceDate: string;
  createdAt: string;
  paymentMethod: PaymentMethod;
  userName: string | null;
  branchName: string | null;
  legacy: boolean;
  /** اشتُري بوحدة أخرى من نفس الصنف (علبة، كرتونة). */
  otherUnit: boolean;
  boughtItemNumber: string;
  boughtItemName: string;
  boughtQuantity: number;
  boughtUnitCost: number;
  quantity: number;
  unitCost: number;
  lineTotal: number;
}

export interface ItemCosts {
  itemId: string | null;
  itemNumber: string;
  itemName: string;
  item: PurchaseItemInfo | null;
  centralAvailable: boolean;
  truncated: boolean;
  rows: CostRow[];
}

export interface CostInvoice {
  invoiceId: string;
  invoiceNumber: number;
  supplierName: string;
  supplierInvoiceNumber: string | null;
  paymentMethod: PaymentMethod;
  invoiceDate: string;
  createdAt: string;
  userName: string | null;
  totalCost: number;
  notes: string | null;
  branchName: string | null;
  legacy: boolean;
  lines: { lineId: string; itemId: string; itemNumber: string; itemName: string; quantity: number; unitCost: number; lineTotal: number }[];
}

export interface CostFilters {
  supplier: string;
  from: string;
  to: string;
  sort: "date" | "invoice";
  /** مع ما اشتُري من نفس الصنف بوحدة أخرى. */
  units: boolean;
}

export const EMPTY_COST_FILTERS: CostFilters = { supplier: "", from: "", to: "", sort: "date", units: true };

/** توريد فعلي له تكلفة: المرتجع والسطر المجاني يظهران في القائمة ولا يدخلان في الأقل والمتوسط. */
export const isSupply = (row: CostRow) => row.quantity > 0 && row.unitCost > 0;

const newestFirst = (a: CostRow, b: CostRow) =>
  b.invoiceDate.localeCompare(a.invoiceDate) || b.createdAt.localeCompare(a.createdAt) || b.invoiceNumber - a.invoiceNumber;

export function visibleRows(rows: CostRow[], filters: CostFilters): CostRow[] {
  return rows
    .filter((row) =>
      (filters.units || !row.otherUnit)
      && (!filters.supplier || row.supplierName === filters.supplier)
      && (!filters.from || row.invoiceDate >= filters.from)
      && (!filters.to || row.invoiceDate <= filters.to))
    .sort((a, b) => (filters.sort === "invoice" ? b.invoiceNumber - a.invoiceNumber || newestFirst(a, b) : newestFirst(a, b)));
}

/** فرق تكلفة كل توريد عن التوريد الذي قبله زمنياً ضمن المعروض (مهما كان ترتيب العرض). */
export function costChanges(rows: CostRow[]): Map<string, number> {
  const supplies = rows.filter(isSupply).sort(newestFirst);
  const changes = new Map<string, number>();
  supplies.forEach((row, index) => {
    const before = supplies[index + 1];
    if (before) changes.set(row.lineId, round4(row.unitCost - before.unitCost));
  });
  return changes;
}

export interface CostSummary {
  last: CostRow | null;
  lowest: CostRow | null;
  highest: CostRow | null;
  /** المتوسط مرجّح بالكمية. */
  average: number | null;
  quantity: number;
  supplies: number;
}

export function summarize(rows: CostRow[]): CostSummary {
  const supplies = rows.filter(isSupply).sort(newestFirst);
  const pick = (better: (a: number, b: number) => boolean) =>
    supplies.reduce<CostRow | null>((best, row) => (!best || better(row.unitCost, best.unitCost) ? row : best), null);
  const quantity = supplies.reduce((sum, row) => sum + row.quantity, 0);
  const value = supplies.reduce((sum, row) => sum + row.quantity * row.unitCost, 0);
  return {
    last: supplies[0] ?? null,
    lowest: pick((a, b) => a < b),
    highest: pick((a, b) => a > b),
    average: quantity > 0 ? round4(value / quantity) : null,
    quantity: round4(quantity),
    supplies: supplies.length,
  };
}

export interface SupplierCost extends CostSummary {
  supplier: string;
  /** أقل «آخر تكلفة» بين من ورّد الصنف خلال آخر 12 شهراً. */
  cheapest: boolean;
}

export function bySupplier(rows: CostRow[], today: string): SupplierCost[] {
  const groups = new Map<string, CostRow[]>();
  for (const row of rows) groups.set(row.supplierName, [...(groups.get(row.supplierName) ?? []), row]);
  const list = [...groups]
    .map(([supplier, own]) => ({ supplier, cheapest: false, ...summarize(own) }))
    .filter((entry) => entry.last);
  const yearAgo = `${Number(today.slice(0, 4)) - 1}${today.slice(4)}`;
  const recent = list.filter((entry) => entry.last!.invoiceDate >= yearAgo);
  const least = Math.min(...recent.map((entry) => entry.last!.unitCost));
  if (recent.length > 1) recent.filter((entry) => entry.last!.unitCost === least).forEach((entry) => { entry.cheapest = true; });
  // من ورّد حديثاً أولاً، والأرخص فالأغلى؛ ثم من انقطع.
  return list.sort((a, b) =>
    Number(recent.includes(b)) - Number(recent.includes(a)) || a.last!.unitCost - b.last!.unitCost || newestFirst(a.last!, b.last!));
}

async function readJson<T>(response: Response, fallback: string): Promise<T> {
  if (response.ok) return (await response.json()) as T;
  if (response.status === 401) throw new SetupClientError("انتهت الجلسة. سجّل الدخول مرة أخرى.");
  const body = (await response.json().catch(() => null)) as { message?: string } | null;
  throw new SetupClientError(body?.message?.trim() || fallback);
}

export function createItemCostClient(session: DeviceSession) {
  const headers = deviceHeaders(session);
  return {
    async search(text: string, exact: boolean) {
      const params = new URLSearchParams({ text: text.trim(), exact: String(exact) });
      return readJson<{ items: CostItem[] }>(await fetch(`/api/purchases/item-costs/search?${params}`, { headers }), "تعذر البحث عن الصنف.");
    },
    async costs(item: Pick<CostItem, "itemId" | "itemNumber">) {
      const params = new URLSearchParams(item.itemId ? { itemId: item.itemId } : { number: item.itemNumber });
      return readJson<ItemCosts>(await fetch(`/api/purchases/item-costs?${params}`, { headers }), "تعذر تحميل تكاليف الصنف.");
    },
    async invoice(invoiceId: string) {
      return readJson<CostInvoice>(await fetch(`/api/purchases/item-costs/invoices/${encodeURIComponent(invoiceId)}`, { headers }), "تعذر تحميل الفاتورة.");
    },
  };
}
