import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { InventoryItem, InventorySession } from "../api/inventory";
import type { DeviceSession } from "../types/setup";
import { reportUnreachable, resetConnectionForTests } from "./connection";
import { InventoryOfflineError, inventoryClientFor } from "./offlineInventory";
import { syncItems } from "./snapshot";
import { setOfflineStoreForTests } from "./store";

const device = { deviceId: "d1", deviceToken: "t", branchId: "b1", follower: true } as DeviceSession;
const session = { sessionId: "s1", inventoryType: "Important", status: "Open", totalItems: 2, countedItems: 0 } as InventorySession;
const line = (number: string, counted = false): InventoryItem => ({
  sessionItemId: `si-${number}`, itemId: `id-${number}`, itemNumber: number, itemName: `صنف ${number}`, isCounted: counted,
  countedQuantity: counted ? 4 : null, countedAt: null, countedByName: null, posted: false, expectedQuantity: null, difference: null, quantityAfterPosting: null,
});
const json = (value: unknown) => new Response(JSON.stringify(value), { headers: { "Content-Type": "application/json" } });

beforeEach(async () => {
  setOfflineStoreForTests();
  resetConnectionForTests(true);
  await syncItems(async () => ({
    items: [{ itemId: "id-carton", itemNumber: "5000", itemName: "كرتونة", nameStrict: "", nameLoose: "", itemType: null, classification: null,
      isActive: true, isProhibited: false, units: [{ unitsPerPackage: 12, internalUnitItemNumber: "100", isBaseUnit: false }], updatedAt: "" }],
    next: null,
  }));
});
afterEach(() => vi.unstubAllGlobals());

describe("inventory offline", () => {
  it("keeps counting a session opened online: items, lookup and package conversion from the saved copy", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json({ session, items: [line("100"), line("200", true)] })));
    const client = inventoryClientFor(device);
    await client.items("s1");

    reportUnreachable();
    vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
    expect((await client.items("s1")).items).toHaveLength(2);
    expect(await client.lookup("s1", "٢٠٠")).toMatchObject({ itemNumber: "200", isCounted: true, countedQuantity: 4, convertedFromPackage: false });
    expect(await client.lookup("s1", "5000")).toMatchObject({ itemNumber: "100", convertedFromPackage: true });
    await expect(client.lookup("s1", "999")).rejects.toMatchObject({ status: 404 });
    // العدّ: لا رمز حالة ⇒ يبقى في طابور الشاشة ويُعاد.
    await expect(client.countBatch("s1", [{ itemId: "id-100", quantity: 3 }])).rejects.toBeInstanceOf(InventoryOfflineError);
  });

  it("asks for a connection to start a new count, to open a session never saved, and to finalize", async () => {
    reportUnreachable();
    const client = inventoryClientFor(device);
    await expect(client.start("Important", [], false)).rejects.toThrow(/بدء جرد جديد يحتاج اتصالاً/);
    await expect(client.items("other")).rejects.toThrow(/غير محفوظة على هذا الجهاز/);
    await expect(client.finalize("s1", [])).rejects.toThrow(/تثبيت الجرد يحتاج اتصالاً/);
  });

  it("resumes offline the open session it saw online", async () => {
    vi.stubGlobal("fetch", vi.fn(async (url: string) => String(url).includes("/open") ? json({ session }) : json({ session, items: [line("100")] })));
    const client = inventoryClientFor(device);
    await client.findOpen("Important", []);
    await client.items("s1");
    reportUnreachable();
    vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
    expect(await client.start("Important", [], false)).toEqual({ session, resumed: true });
  });
});
