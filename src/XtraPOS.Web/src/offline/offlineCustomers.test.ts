import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { normalizeLoose, normalizeStrict } from "./arabicSearch";
import { reportUnreachable, resetConnectionForTests } from "./connection";
import {
  customerClientFor,
  customerSender,
  needsStepDownOffline,
  offlineCustomer,
  offlineRoutingClient,
  rememberRouting,
  searchCustomers,
  syncCustomers,
  type OfflineCustomer,
  type OfflineCustomerPayload,
} from "./offlineCustomers";
import { pendingEntries, resetOutboxForTests } from "./outbox";
import { setOfflineStoreForTests } from "./store";

const session = { deviceId: "d1", deviceToken: "t", follower: true } as DeviceSession;

function customer(number: string, name: string, extra: Partial<OfflineCustomer> = {}): OfflineCustomer {
  return {
    customerId: `c-${number}`, customerNumber: number, name, nameStrict: normalizeStrict(name), nameLoose: normalizeLoose(name),
    phone: null, normalizedPhone: null, secondaryNormalizedPhone: null, customerClassificationId: null, classificationName: null,
    priceTypeId: "p0", priceCode: "Price0", variableValueDiscountPercent: null, isActive: true, notes: null,
    whatsAppPhoneE164: null, phoneVerificationStatus: "Verified", specialPrices: [], ...extra,
  };
}

const body = {
  customerNumber: "900", name: "أحمد جديد", phone: "0599111222", whatsAppCountryCode: "+970", whatsAppConsent: false,
  customerClassificationId: "cl1", priceTypeId: "p1", verificationId: "v1",
};

beforeEach(async () => {
  setOfflineStoreForTests();
  resetOutboxForTests();
  resetConnectionForTests(true);
  await syncCustomers(async () => ({
    customers: [customer("55", "محمد علي", { normalizedPhone: "0599000111" }), customer("56", "سامي", { isActive: false })],
    next: null,
    mayRequireVerification: true,
  }));
});
afterEach(() => vi.unstubAllGlobals());

describe("offline customers", () => {
  it("searches by number, phone and Arabic name", async () => {
    const all = [customer("55", "محمد علي", { normalizedPhone: "0599000111" }), customer("7", "أحمد")];
    expect(searchCustomers(all, "٥٥").map((found) => found.customerNumber)).toEqual(["55"]);
    expect(searchCustomers(all, "0599-000-111").map((found) => found.customerNumber)).toEqual(["55"]);
    expect(searchCustomers(all, "احمد").map((found) => found.customerNumber)).toEqual(["7"]);
  });

  it("registers a new customer offline: shown at once, sent unverified with its device id", async () => {
    reportUnreachable();
    const client = customerClientFor(session);
    const saved = await client.saveCustomer(body);
    expect(saved).toMatchObject({ offline: true, customerNumber: "900", phoneVerificationStatus: "Unverified" });
    expect((await client.search("900")).customers.map((found) => found.name)).toEqual(["أحمد جديد"]);

    const [queued] = await pendingEntries();
    const payload = queued.payload as OfflineCustomerPayload;
    expect(payload.customerId).toBe(saved.customerId);
    expect(payload.body.verificationId).toBeUndefined();

    const fetchMock = vi.fn(async () => new Response("{}"));
    vi.stubGlobal("fetch", fetchMock);
    expect(await customerSender(session)(queued)).toEqual({ outcome: "sent" });
    const sent = JSON.parse((fetchMock.mock.calls[0] as unknown as [string, RequestInit])[1].body as string);
    expect(sent.offlineCustomerId).toBe(saved.customerId);
    expect((await offlineCustomer(saved.customerId))?.pendingUpload).toBe(false);
  });

  it("refuses a customer number already saved, and editing a customer offline", async () => {
    reportUnreachable();
    const client = customerClientFor(session);
    await expect(client.saveCustomer({ ...body, customerNumber: "55" })).rejects.toThrow("رقم الزبون مستخدم بالفعل.");
    await expect(client.saveCustomer(body, "c-55")).rejects.toThrow(/تعديل بيانات زبون يحتاج اتصالاً/);
  });

  it("keeps customers registered offline that have not reached the centre when the copy is refreshed", async () => {
    reportUnreachable();
    const saved = await customerClientFor(session).saveCustomer(body);
    await syncCustomers(async () => ({ customers: [customer("55", "محمد علي")], next: null, mayRequireVerification: false }));
    expect(await offlineCustomer(saved.customerId)).toBeTruthy();
    expect(await offlineCustomer("c-56")).toBeUndefined();
  });

  it("prices at the lower level customers who need verification, or whose decision is unknown while rules are active", async () => {
    expect(await needsStepDownOffline("c-55")).toBe(true);
    await rememberRouting("c-55", { action: "None", required: false, ruleName: null, hasMembership: false });
    expect(await needsStepDownOffline("c-55")).toBe(false);
    await rememberRouting("c-55", { action: "Verify", required: true, ruleName: "ذهبي", hasMembership: true });
    expect(await needsStepDownOffline("c-55")).toBe(true);
  });

  it("asks the centre for verification online and remembers it; offline no verification popup", async () => {
    const decide = vi.fn(async () => ({ action: "Verify" as const, required: true, ruleName: "r", hasMembership: true }));
    const client = offlineRoutingClient(session, { decide });
    expect((await client.decide("c-55")).action).toBe("Verify");
    reportUnreachable();
    expect((await client.decide("c-55")).action).toBe("None");
    expect(decide).toHaveBeenCalledTimes(1);
    expect(await needsStepDownOffline("c-55")).toBe(true);
  });
});
