import { cleanup, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { bySupplier, costChanges, EMPTY_COST_FILTERS, summarize, visibleRows, type CostRow } from "../api/itemCosts";
import type { DeviceSession } from "../types/setup";
import { ItemCostScreen } from "./ItemCostScreen";

const session = { deviceId: "device", deviceToken: "token", branchName: "الفرع" } as DeviceSession;

const row = (id: string, invoiceDate: string, unitCost: number, patch: Partial<CostRow> = {}): CostRow => ({
  lineId: id, invoiceId: `inv-${id}`, invoiceNumber: 10, supplierInvoiceNumber: null, supplierName: "شركة النور", invoiceDate, createdAt: `${invoiceDate}T08:00:00Z`,
  paymentMethod: "Credit", userName: "طارق", branchName: "المخزن", legacy: false, otherUnit: false, boughtItemNumber: "1300", boughtItemName: "معسل",
  boughtQuantity: 10, boughtUnitCost: unitCost, quantity: 10, unitCost, lineTotal: unitCost * 10, ...patch,
});

const rows = [
  row("a", "2026-10-01", 90, { invoiceNumber: 300 }),
  row("c", "2026-12-20", 95, { invoiceNumber: 60, supplierName: "مؤسسة الأمل", quantity: 30 }),
  row("b", "2026-11-01", 100, { invoiceNumber: 301 }),
  row("r", "2026-12-25", 95, { invoiceNumber: 61, quantity: -2 }),
  row("k", "2026-09-01", 8, { invoiceNumber: 299, otherUnit: true }),
];

afterEach(() => { cleanup(); vi.unstubAllGlobals(); });

function stub(items: unknown[]) {
  const urls: string[] = [];
  vi.stubGlobal("fetch", vi.fn((url: string) => {
    urls.push(decodeURIComponent(url));
    const body = url.includes("/search?") ? { items }
      : url.includes("/invoices/") ? { invoiceId: "inv-c", invoiceNumber: 60, supplierName: "مؤسسة الأمل", supplierInvoiceNumber: "A-77", paymentMethod: "Credit", invoiceDate: "2026-12-20", createdAt: "2026-12-20T08:00:00Z", userName: "طارق", totalCost: 950, notes: null, branchName: "المخزن", legacy: false,
        lines: [{ lineId: "c", itemId: "i", itemNumber: "1300", itemName: "معسل", quantity: 10, unitCost: 95, lineTotal: 950 }] }
        : { itemId: "i", itemNumber: "1300", itemName: "معسل فرنسي", item: null, centralAvailable: true, truncated: false, rows };
    return Promise.resolve({ ok: true, status: 200, json: async () => body, headers: new Headers() });
  }));
  return urls;
}

const item = { itemId: "i", itemNumber: "1300", itemName: "معسل فرنسي", isActive: true };

describe("تكلفة صنف", () => {
  it("orders by date, or by invoice number, newest first", () => {
    expect(visibleRows(rows, EMPTY_COST_FILTERS).map((entry) => entry.lineId)).toEqual(["r", "c", "b", "a", "k"]);
    expect(visibleRows(rows, { ...EMPTY_COST_FILTERS, sort: "invoice" }).map((entry) => entry.invoiceNumber)).toEqual([301, 300, 299, 61, 60]);
    expect(visibleRows(rows, { ...EMPTY_COST_FILTERS, units: false, from: "2026-11-01", to: "2026-12-20" }).map((entry) => entry.lineId)).toEqual(["c", "b"]);
  });

  it("keeps returns out of the summary and compares each supply with the one before it", () => {
    const own = visibleRows(rows, { ...EMPTY_COST_FILTERS, units: false });
    const summary = summarize(own);
    expect([summary.last?.unitCost, summary.lowest?.unitCost, summary.highest?.unitCost, summary.average, summary.quantity, summary.supplies]).toEqual([95, 90, 100, 95, 50, 3]);
    const changes = costChanges(own);
    expect([changes.get("c"), changes.get("b"), changes.get("a"), changes.get("r")]).toEqual([-5, 10, undefined, undefined]);
  });

  it("marks the cheapest supplier only among recent ones", () => {
    const list = bySupplier([...rows.slice(0, 3), row("old", "2019-01-01", 20, { supplierName: "قديم" })], "2026-12-30");
    expect(list.map((entry) => [entry.supplier, entry.cheapest])).toEqual([["مؤسسة الأمل", true], ["شركة النور", false], ["قديم", false]]);
  });

  it("searches the exact number by default, opens the single result, and shows its invoice", async () => {
    const urls = stub([item]);
    render(<ItemCostScreen session={session} onBack={() => undefined} />);
    expect((screen.getByRole("checkbox", { name: "مطابقة" }) as HTMLInputElement).checked).toBe(true);
    fireEvent.change(screen.getByRole("searchbox"), { target: { value: "1300" } });
    fireEvent.click(screen.getByRole("button", { name: "بحث" }));
    const table = await screen.findByRole("table");
    expect(urls).toEqual(["/api/purchases/item-costs/search?text=1300&exact=true", "/api/purchases/item-costs?itemId=i"]);
    expect(within(table).getAllByRole("row")[2].textContent).toContain("مؤسسة الأمل");
    fireEvent.click(within(table).getByRole("button", { name: "عرض الفاتورة 60" }));
    const dialog = await screen.findByRole("dialog", { name: "عرض الفاتورة" });
    await waitFor(() => expect(dialog.textContent).toContain("A-77"));
    expect(urls[2]).toBe("/api/purchases/item-costs/invoices/inv-c");
  });

  it("searches similar numbers when «مطابقة» is cleared, and lets the user pick", async () => {
    const urls = stub([]);
    render(<ItemCostScreen session={session} onBack={() => undefined} />);
    fireEvent.change(screen.getByRole("searchbox"), { target: { value: "130" } });
    fireEvent.click(screen.getByRole("button", { name: "بحث" }));
    await screen.findByText("لا يوجد صنف مطابق لـ «130».");
    stub([item, { ...item, itemId: null, itemNumber: "1301", isActive: false }]).push(...urls);
    fireEvent.click(screen.getByRole("button", { name: "ابحث في الأرقام الشبيهة" }));
    expect((await within(await screen.findByRole("list", { name: "الأصناف" })).findAllByRole("button")).length).toBe(2);
    expect((screen.getByRole("checkbox", { name: "مطابقة" }) as HTMLInputElement).checked).toBe(false);
  });
});
