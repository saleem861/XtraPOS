import { beforeEach, describe, expect, it, vi } from "vitest";
import { offlineItems, readSyncMark, syncItems, type OfflineItem } from "./snapshot";
import { setOfflineStoreForTests } from "./store";

const item = (number: string): OfflineItem => ({
  itemId: `id-${number}`, itemNumber: number, itemName: `صنف ${number}`, nameStrict: "", nameLoose: "",
  itemType: null, classification: null, isActive: true, isProhibited: false, units: [], updatedAt: "2026-12-21T00:00:00Z",
});

beforeEach(() => { setOfflineStoreForTests(); });

describe("items snapshot", () => {
  it("downloads every page and replaces what was saved, dropping deleted items", async () => {
    await syncItems(async () => ({ items: [item("9")], next: null }));
    const load = vi.fn(async (after: string | null) => after === null
      ? { items: [item("1"), item("2")], next: "2" }
      : { items: [item("3")], next: null });

    const mark = await syncItems(load, () => new Date("2026-12-21T09:30:00Z"));

    expect(load.mock.calls.map(([after]) => after)).toEqual([null, "2"]);
    expect((await offlineItems()).map((saved) => saved.itemNumber).sort()).toEqual(["1", "2", "3"]);
    expect(mark).toEqual({ syncedAt: "2026-12-21T09:30:00.000Z", count: 3 });
    expect(await readSyncMark("items")).toEqual(mark);
  });

  it("keeps the previous copy whole when the connection drops mid-way", async () => {
    await syncItems(async () => ({ items: [item("1")], next: null }));
    const load = vi.fn(async (after: string | null) => {
      if (after) throw new TypeError("Failed to fetch");
      return { items: [item("5")], next: "5" };
    });

    await expect(syncItems(load)).rejects.toThrow();
    expect((await offlineItems()).map((saved) => saved.itemNumber)).toEqual(["1"]);
  });
});
