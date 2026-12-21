import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutClientError, NETWORK_FAILURE, type CompletedSale } from "../api/checkout";
import { addFixedLine, createCart, type CartDraft } from "../cart/model";
import type { DeviceSession } from "../types/setup";
import { normalizeLoose, normalizeStrict } from "./arabicSearch";
import { reportUnreachable, resetConnectionForTests } from "./connection";
import {
  offlineCheckoutClient,
  offlineQuote,
  rememberNextSaleNumber,
  saleSender,
  searchItems,
  type OfflineSalePayload,
} from "./offlineSale";
import { enqueue, pendingEntries, resetOutboxForTests } from "./outbox";
import type { OfflineItem } from "./snapshot";
import { setOfflineStoreForTests } from "./store";

const session = { deviceId: "d1", deviceToken: "t", follower: true } as DeviceSession;
const scope = { businessId: "b", branchId: "br", stationId: "s", deviceId: "d1", userId: "u1" };

function item(number: string, name: string, price = 10, extra: Partial<OfflineItem> = {}): OfflineItem {
  return {
    itemId: `id-${number}`, itemNumber: number, itemName: name, nameStrict: normalizeStrict(name), nameLoose: normalizeLoose(name),
    itemType: null, classification: null, isActive: true, isProhibited: false, units: [],
    prices: [
      { priceTypeId: "p0", priceCode: "Price0", price, priceSource: "CentralDefault" },
      { priceTypeId: "p1", priceCode: "Price1", price: price - 1, priceSource: "CentralDefault" },
    ],
    updatedAt: "2026-12-21T00:00:00Z", ...extra,
  };
}

function cartWith(price = "10", quantity = "2"): CartDraft {
  return addFixedLine(createCart(scope, "cart-1"), offlineQuote(item("100", "قهوة", Number(price)), null), quantity);
}

const cash = (amount: string, tendered: string | null = amount) => [{ method: "Cash", amount, tenderedAmount: tendered, clientPaymentKey: "k1" }];

beforeEach(() => {
  setOfflineStoreForTests();
  resetOutboxForTests();
  resetConnectionForTests(true);
});
afterEach(() => vi.unstubAllGlobals());

describe("offline item search", () => {
  const items = [item("100", "قهوة عربية"), item("2001", "أرز بسمتي"), item("300", "شاي أخضر", 5, { isActive: false })];
  const query = { search: "", activity: "active" as const, page: 1, pageSize: 25, sort: "number" as const };

  it("finds by number first, then by Arabic name with the server's normalisation", () => {
    expect(searchItems(items, { ...query, search: "١٠٠", exact: true }).items.map((found) => found.itemNumber)).toEqual(["100"]);
    expect(searchItems(items, { ...query, search: "ارز" }).items.map((found) => found.itemNumber)).toEqual(["2001"]);
    expect(searchItems(items, { ...query, search: "عربيه" }).items.map((found) => found.itemNumber)).toEqual(["100"]);
    expect(searchItems(items, { ...query, search: "شاي" }).totalCount).toBe(0);
  });

  it("shows the regular price when asked", () => {
    expect(searchItems(items, { ...query, search: "100", resolvePrice: true }).items[0].resolvedPrice).toBe(10);
  });
});

describe("offline pricing", () => {
  it("prices with the branch regular price, and refuses what is not for sale", () => {
    expect(offlineQuote(item("100", "قهوة", 12.5), null)).toMatchObject({ unitPrice: "12.5", priceTypeCode: "Price0" });
    expect(() => offlineQuote(item("100", "قهوة", 1, { isProhibited: true }), null)).toThrow("الصنف غير متاح للبيع.");
  });

  it("asks for a connection for a named customer", () => {
    const shown = vi.fn();
    window.addEventListener("vellpos-online-required", shown);
    expect(() => offlineQuote(item("100", "قهوة"), "customer-1")).toThrow(/زبون محدد/);
    expect(shown).toHaveBeenCalled();
    window.removeEventListener("vellpos-online-required", shown);
  });
});

describe("offline checkout", () => {
  const online = { checkout: vi.fn(async (): Promise<CompletedSale> => ({ saleId: "s", saleNumber: 300000010, total: "20", payments: [], idempotentReplay: false })) };

  it("saves the sale with the next number of this point and the change, and queues it", async () => {
    reportUnreachable();
    await rememberNextSaleNumber("d1", 300000011);
    const client = offlineCheckoutClient(session, "u1", online, () => new Date("2026-12-21T10:00:00Z"));

    const completed = await client.checkout(cartWith(), cash("20", "50"));

    expect(completed).toMatchObject({ offline: true, saleNumber: 300000011, total: "20" });
    expect(completed.payments[0].changeAmount).toBe("30");
    const [queued] = await pendingEntries();
    const payload = queued.payload as OfflineSalePayload;
    expect(queued.id).toBe("cart-1");
    expect(JSON.parse(payload.body).offline).toEqual({ soldAt: "2026-12-21T10:00:00.000Z", saleNumber: 300000011, cashierUserId: "u1" });
    expect(online.checkout).not.toHaveBeenCalled();
    // الرقم التالي محجوز للفاتورة التالية.
    expect((await client.checkout({ ...cartWith(), cartId: "cart-2" }, cash("20"))).saleNumber).toBe(300000012);
  });

  it("refuses a named customer offline without using a number", async () => {
    reportUnreachable();
    await rememberNextSaleNumber("d1", 300000011);
    const client = offlineCheckoutClient(session, "u1", online);
    await expect(client.checkout({ ...cartWith(), customerId: "c1" }, cash("20"))).rejects.toThrow(/زبون محدد/);
    expect((await client.checkout(cartWith(), cash("20"))).saleNumber).toBe(300000011);
  });

  it("sells online normally and remembers the next number", async () => {
    const client = offlineCheckoutClient(session, "u1", online);
    expect((await client.checkout(cartWith(), cash("20"))).offline).toBeUndefined();
    reportUnreachable();
    expect((await client.checkout({ ...cartWith(), cartId: "cart-3" }, cash("20"))).saleNumber).toBe(300000011);
  });

  it("saves the sale when the request does not reach the centre", async () => {
    const lost = { checkout: vi.fn(async (): Promise<CompletedSale> => { throw new CheckoutClientError("خادم الفرع غير متاح.", NETWORK_FAILURE); }) };
    const completed = await offlineCheckoutClient(session, "u1", lost).checkout(cartWith(), cash("20"));
    expect(completed.offline).toBe(true);
    expect(await pendingEntries()).toHaveLength(1);
  });

  it("keeps the order: a new sale waits behind saved sales that could not be sent", async () => {
    await enqueue("sale", { body: "{}" }, "u1", "old-cart");
    const client = offlineCheckoutClient(session, "u1", online);
    // لا مُرسِل مسجّل ⇒ تبقى القديمة، فتُحفظ الجديدة بعدها.
    const completed = await client.checkout(cartWith(), cash("20"));
    expect(completed.offline).toBe(true);
    expect((await pendingEntries()).map((entry) => entry.id)).toEqual(["old-cart", "cart-1"]);
  });
});

describe("sending saved sales", () => {
  const entry = { id: "cart-1", kind: "sale", userId: "u1", createdAt: "", attempts: 0, status: "pending" as const, payload: { body: "{}" } };

  it("is sent when the centre accepts it, and waits when the centre is down or the user must sign in", async () => {
    const respond = (status: number, body: object) => vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify(body), { status })));
    respond(200, { saleNumber: 300000020 });
    expect(await saleSender(session)(entry)).toEqual({ outcome: "sent" });
    respond(503, {});
    expect((await saleSender(session)(entry)).outcome).toBe("retry");
    respond(401, {});
    expect(await saleSender(session)(entry)).toEqual({ outcome: "retry", reason: "سجّل الدخول متصلاً لإرسال الفواتير المحفوظة." });
    respond(409, { message: "الصنف غير موجود." });
    expect(await saleSender(session)(entry)).toEqual({ outcome: "rejected", reason: "الصنف غير موجود." });
  });
});
