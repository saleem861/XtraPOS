import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { PosScreen } from "../components/PosScreen";
import { DEVICE_TYPE_POS, type CurrentUser, type DeviceSession } from "../types/setup";
import { normalizeLoose, normalizeStrict } from "./arabicSearch";
import { reportUnreachable, resetConnectionForTests } from "./connection";
import { OFFLINE_SAVED_MESSAGE, rememberNextSaleNumber, type OfflineSalePayload } from "./offlineSale";
import { pendingEntries, resetOutboxForTests } from "./outbox";
import { syncItems } from "./snapshot";
import { setOfflineStoreForTests } from "./store";
import { screenWorksOffline } from "./worksOffline";

vi.mock("../cart/draftStore", () => ({
  createIndexedDbDraftDatabase: () => ({ get: async () => null, put: async () => undefined, remove: async () => undefined }),
  loadDraft: async () => null,
  saveDraft: async () => undefined,
  recordCartStorageEvent: () => undefined,
  publishCartRestoreView: () => undefined,
}));

const session = {
  deviceId: "device", businessId: "business", branchId: "branch", stationId: "station", deviceName: "حاسوب 3",
  deviceType: DEVICE_TYPE_POS, deviceToken: "token", registeredAt: "2026-12-01", businessName: "Smoker World",
  branchName: "فرع سوق الذهب", branchType: "Retail", stationName: "حاسوب 3", stationNumber: 3, follower: true,
} satisfies DeviceSession;

const user = {
  userId: "cashier", username: "cashier", displayName: "سليم", roles: [], permissions: [],
  businessName: "Smoker World", branchName: "فرع سوق الذهب", stationName: "حاسوب 3", deviceName: "حاسوب 3",
} satisfies CurrentUser;

beforeEach(async () => {
  setOfflineStoreForTests();
  resetOutboxForTests();
  resetConnectionForTests(true);
  await syncItems(async () => ({
    items: [{
      itemId: "id-224", itemNumber: "224", itemName: "معسل تفاحتين", nameStrict: normalizeStrict("معسل تفاحتين"), nameLoose: normalizeLoose("معسل تفاحتين"),
      itemType: null, classification: null, isActive: true, isProhibited: false, units: [],
      prices: [{ priceTypeId: "p0", priceCode: "Price0", price: 15, priceSource: "CentralDefault" }], updatedAt: "",
    }],
    next: null,
  }));
  await rememberNextSaleNumber("device", 300000041);
  reportUnreachable();
  vi.stubGlobal("fetch", vi.fn(async () => { throw new TypeError("Failed to fetch"); }));
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

it("sells for cash without internet from the saved items and queues the invoice", async () => {
  const cashier = userEvent.setup();
  render(<PosScreen session={session} user={user} onBack={() => undefined} />);

  await screen.findByLabelText("رقم الصنف");
  expect(screenWorksOffline()).toBe(true);
  expect(screen.queryByText(/دون اتصال/)).toBeNull();
  await cashier.type(await screen.findByLabelText("رقم الصنف"), "#224{Enter}");
  expect(await screen.findByText(/معسل تفاحتين/)).toBeTruthy();
  await cashier.keyboard("{F9}");
  const dialog = await screen.findByRole("dialog", { name: "إتمام البيع" });
  await cashier.type(within(dialog).getByLabelText("المبلغ المستلم"), "20");
  await cashier.click(within(dialog).getByRole("button", { name: "تأكيد الدفع" }));

  expect(await screen.findByText(OFFLINE_SAVED_MESSAGE)).toBeTruthy();
  const queued = await pendingEntries();
  expect(queued).toHaveLength(1);
  const body = JSON.parse((queued[0].payload as OfflineSalePayload).body);
  expect(body.lines[0]).toMatchObject({ itemId: "id-224", quantity: 1, expectedUnitPrice: 15 });
  expect(body.offline).toMatchObject({ saleNumber: 300000041, cashierUserId: "cashier" });
  expect(body.payments[0]).toMatchObject({ method: "Cash", amount: 15, tenderedAmount: 20 });
  await waitFor(() => expect(screen.queryByText(/معسل تفاحتين/)).toBeNull());
});
