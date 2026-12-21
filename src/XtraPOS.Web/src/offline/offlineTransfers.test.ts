import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { TransferDetail } from "../api/transfers";
import type { DeviceSession } from "../types/setup";
import { normalizeLoose, normalizeStrict } from "./arabicSearch";
import { reportUnreachable, resetConnectionForTests } from "./connection";
import { handledOffline } from "./onlineRequired";
import { OFFLINE_RECEIVED_TEXT, transferClientFor, transferReceiveSender, transferSendSender } from "./offlineTransfers";
import { pendingEntries, resetOutboxForTests } from "./outbox";
import { syncItems, type OfflineItem } from "./snapshot";
import { setOfflineStoreForTests } from "./store";

const session = { deviceId: "d1", deviceToken: "t", follower: true } as DeviceSession;
const json = (value: unknown, status = 200) => new Response(JSON.stringify(value), { status, headers: { "Content-Type": "application/json" } });
const item = (number: string, name: string, units: OfflineItem["units"] = []): OfflineItem => ({
  itemId: `id-${number}`, itemNumber: number, itemName: name, nameStrict: normalizeStrict(name), nameLoose: normalizeLoose(name),
  itemType: null, classification: null, isActive: true, isProhibited: false, units, updatedAt: "",
});
const detail = {
  transfer: { transferId: "t1", transferNumber: 7, status: "InTransit", statusText: "مرسلة", canReceive: true, hasDifference: false, requiresReceipt: true },
  lines: [{ lineId: "l1", itemId: "id-100", itemNumber: "100", quantity: 10, receivedQuantity: null }],
} as unknown as TransferDetail;

beforeEach(async () => {
  setOfflineStoreForTests();
  resetOutboxForTests();
  resetConnectionForTests(true);
  await syncItems(async () => ({
    items: [item("100", "علبة سجائر"), item("5000", "كروز سجائر", [{ unitsPerPackage: 10, internalUnitItemNumber: "100", isBaseUnit: false }])],
    next: null,
  }));
});
afterEach(() => vi.unstubAllGlobals());

describe("transfers offline", () => {
  it("opens the transfer screen and finds items from the saved copy, a carton shown by its unit", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json({ currentBranchId: "b1", currentPosNumber: 3, points: [], requireReceipt: true, canManageSettings: false, branches: [] })));
    const client = transferClientFor(session);
    await client.setup();
    reportUnreachable();
    vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
    expect((await client.setup()).currentBranchId).toBe("b1");
    const [carton] = (await client.items("5000")).items;
    expect(carton).toMatchObject({ itemNumber: "5000", ownerItemNumber: "100", unitsPerItem: 10, onHand: null, valid: true });
    expect((await client.items("سجائر")).items.map((found) => found.itemNumber).sort()).toEqual(["100", "5000"]);
    expect(await client.quantities("b2", ["id-100"])).toEqual({ quantities: {} });
  });

  it("confirms receipt of an incoming transfer offline and sends it when the connection is back", async () => {
    vi.stubGlobal("fetch", vi.fn(async () => json(detail)));
    const client = transferClientFor(session);
    await client.get("t1");
    reportUnreachable();
    const result = await client.receive("t1", [{ lineId: "l1", receivedQuantity: 9 }]);
    expect(result.transfer).toMatchObject({ status: "Received", statusText: OFFLINE_RECEIVED_TEXT, canReceive: false, hasDifference: true });
    expect((await client.get("t1")).lines[0].receivedQuantity).toBe(9);

    const [queued] = await pendingEntries();
    const fetchMock = vi.fn(async () => json(detail));
    vi.stubGlobal("fetch", fetchMock);
    expect(await transferReceiveSender(session)(queued)).toEqual({ outcome: "sent" });
    expect(JSON.parse((fetchMock.mock.calls[0] as unknown as [string, RequestInit])[1].body as string)).toEqual({ lines: [{ lineId: "l1", receivedQuantity: 9 }] });
  });

  it("uploads a transfer confirmed offline in one call and treats rejection and outage apart", async () => {
    const entry = { id: "transfer-send:t1", kind: "transfer-send", payload: { transferId: "t1", request: { transferId: "t1", lines: [] } }, userId: "", createdAt: "", attempts: 0, status: "pending" as const };
    const fetchMock = vi.fn(async () => json(detail));
    vi.stubGlobal("fetch", fetchMock);
    expect(await transferSendSender(session)(entry)).toEqual({ outcome: "sent" });
    expect((fetchMock.mock.calls[0] as unknown as [string])[0]).toBe("/api/transfers/t1/offline-send");
    expect(await transferClientFor(session).get("t1").catch(() => null)).not.toBeNull();
    vi.stubGlobal("fetch", vi.fn(async () => json({ message: "الكمية لا تكفي" }, 400)));
    expect(await transferSendSender(session)(entry)).toEqual({ outcome: "rejected", reason: "الكمية لا تكفي" });
    vi.stubGlobal("fetch", vi.fn(async () => json({}, 503)));
    expect((await transferSendSender(session)(entry)).outcome).toBe("retry");
  });

  it("asks for a connection to unsend, delete, or open a transfer never seen", async () => {
    reportUnreachable();
    const client = transferClientFor(session);
    await expect(client.unsend("t1")).rejects.toThrow(/إلغاء تثبيت التحويل يحتاج اتصالاً/);
    await expect(client.remove("t1")).rejects.toThrow(/حذف التحويل يحتاج اتصالاً/);
    await expect(client.get("t9")).rejects.toThrow(/غير محفوظ على هذا الجهاز/);
  });

  it("leaves screens that work offline to explain themselves", () => {
    expect(handledOffline("/api/transfers/t1/send")).toBe(true);
    expect(handledOffline("/api/pos/checkout")).toBe(true);
    expect(handledOffline("/api/cash-drawer/counts")).toBe(false);
  });
});
