import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { appendPage, pageNumbers, starGlyphs, type PurchaseLine, type PurchasesPage } from "../api/customerPurchases";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { CustomerPurchasesScreen } from "./CustomerPurchasesScreen";
import { thresholdsProblem } from "./CustomerStarsSettingsScreen";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const session = {
  deviceId: "d1", businessId: "b", branchId: "br", stationId: "s", deviceName: "صندوق 1", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "Labtop", branchType: "Retail", stationName: "كاونتر 1", stationNumber: 1,
} as DeviceSession;

const user = {
  userId: "u", username: "cashier", displayName: "أمين", roles: [], permissions: ["POS.Sell"],
  businessName: "المتجر", branchName: "Labtop", stationName: "كاونتر 1", deviceName: "صندوق 1",
} as CurrentUser;

function line(n: number): PurchaseLine {
  return {
    lineId: `l${n}`, saleId: `s${Math.floor(n / 2)}`, saleNumber: 1000 + Math.floor(n / 2), completedAt: "2026-11-20T10:00:00Z", branchName: "Labtop", stationNumber: 1, stationName: "كاونتر 1",
    cashier: "أمين", itemNumber: `i${n}`, itemName: `صنف ${n}`, quantity: 2, unitPrice: 5, total: 10, earn: null,
  };
}

function page(skip: number, count: number, hasMore: boolean): PurchasesPage {
  return {
    source: "central",
    notice: null,
    customer: { customerId: "c1", customerNumber: "55", name: "سعاد", phone: "0599" },
    seeTotals: false,
    totals: { count: 38, lineCount: 75, salesTotal: null, earnTotal: null, itemNumber: null, itemName: null, itemQuantity: null, itemTotal: null },
    stars: skip === 0
      ? { stars: 3, windowDays: 90, windowTotal: 0, previousTotal: 0, trend: "Up", changePercent: 25, nextStarAt: null, neededForNext: null, thresholdsAreDefault: true }
      : null,
    skip,
    hasMore,
    lines: Array.from({ length: count }, (_, index) => line(skip + index)),
  };
}

describe("CustomerPurchasesScreen", () => {
  it("opens on the sale's customer, shows the stars and moves between numbered pages", async () => {
    const calls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      calls.push(url);
      const skip = Number(new URL(url, "http://local").searchParams.get("skip"));
      const body = skip === 0 ? page(0, 50, true) : page(50, 25, false);
      return Promise.resolve({ ok: true, status: 200, json: async () => body });
    }));

    render(<CustomerPurchasesScreen session={session} user={user} initialCustomer={{ customerId: "c1", customerNumber: "55", name: "سعاد" }} onBack={() => {}} />);
    expect(await screen.findByText("في تقدم +25%")).toBeTruthy();
    expect(screen.getByLabelText("3 من 5 نجوم")).toBeTruthy();
    expect(calls[0]).toContain("/api/customers/c1/purchases?skip=0&take=50");
    expect(screen.queryByText("مجموع المشتريات")).toBeNull();

    expect(await screen.findByText("الأسطر 1–50 من 75")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "2" }));
    await waitFor(() => expect(screen.getByText("الأسطر 51–75 من 75")).toBeTruthy());
    expect(calls.some((url) => url.includes("skip=50"))).toBe(true);
    expect(screen.getByText("صنف 74")).toBeTruthy();
    expect(screen.queryByText("صنف 0")).toBeNull();
    // النجوم تبقى بعد الانتقال للصفحة الثانية.
    expect(screen.getByLabelText("3 من 5 نجوم")).toBeTruthy();
    expect((screen.getByRole("button", { name: "الصفحة التالية" }) as HTMLButtonElement).disabled).toBe(true);

    await userEvent.click(screen.getByRole("button", { name: "الصفحة السابقة" }));
    await waitFor(() => expect(screen.getByText("الأسطر 1–50 من 75")).toBeTruthy());
  });

  it("shows old-system lines marked «قديم» and opens their invoice from the archive", async () => {
    const calls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      calls.push(url);
      if (url.includes("/legacy-invoices/")) {
        return Promise.resolve({ ok: true, status: 200, json: async () => ({ saleNumber: "88123", customerName: "إيمان", lines: [{ number: 1, itemNumber: "old1", name: "صنف قديم", quantity: 1, unitPrice: 7, total: 7 }], total: 7 }) });
      }
      const body = page(0, 1, false);
      body.totals.lineCount = 2;
      body.lines.push({ ...line(9), lineId: "legacy-9", saleId: null, legacy: true, legacyInvoiceId: 77, saleNumber: 88123, itemName: "صنف قديم" });
      return Promise.resolve({ ok: true, status: 200, json: async () => body });
    }));

    render(<CustomerPurchasesScreen session={session} user={user} initialCustomer={{ customerId: "c1", customerNumber: "55", name: "سعاد" }} onBack={() => {}} />);
    const cell = await screen.findByText("صنف قديم");
    expect(screen.getByText("قديم")).toBeTruthy();
    fireEvent.click(cell);
    fireEvent.click(cell);
    expect(await screen.findByRole("button", { name: /طباعة وصل/ })).toBeTruthy();
    expect(calls.some((url) => url.includes("/api/customers/legacy-invoices/77"))).toBe(true);
    expect(calls.some((url) => url.includes("/sales-inquiry/"))).toBe(false);
  });

  it("lists item lines and opens the invoice only on a double click", async () => {
    const calls: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      calls.push(url);
      if (url.includes("/sales-inquiry/")) {
        return Promise.resolve({ ok: true, status: 200, json: async () => ({ saleNumber: "1001", customerName: "سعاد", lines: [{ number: 1, itemNumber: "i2", name: "صنف 2", quantity: 2, unitPrice: 5, total: 10 }], total: 10 }) });
      }
      return Promise.resolve({ ok: true, status: 200, json: async () => page(0, 4, false) });
    }));

    render(<CustomerPurchasesScreen session={session} user={user} initialCustomer={{ customerId: "c1", customerNumber: "55", name: "سعاد" }} onBack={() => {}} />);
    const cell = await screen.findByText("صنف 2");
    expect(screen.getByText("صنف 3")).toBeTruthy();
    fireEvent.click(cell);
    expect(calls.some((url) => url.includes("/sales-inquiry/"))).toBe(false);
    fireEvent.click(cell);
    expect(await screen.findByRole("button", { name: /طباعة وصل/ })).toBeTruthy();
    expect(calls.some((url) => url.includes("/api/pos/sales-inquiry/s1?"))).toBe(true);
  });

  it("does not open purchases for the general customer", () => {
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, status: 200, json: async () => ({ items: [], total: 0 }) })));
    render(<CustomerPurchasesScreen session={session} user={user} initialCustomer={{ customerId: "g", customerNumber: "1" }} onBack={() => {}} />);
    expect(screen.queryByText("سعاد")).toBeNull();
  });
});

describe("customer star helpers", () => {
  it("draws five stars, merges pages without repeats and checks the thresholds", () => {
    expect(starGlyphs(3)).toBe("★★★☆☆");
    expect(pageNumbers(1, 1)).toEqual([1]);
    expect(pageNumbers(1, 10)).toEqual([1, 2, 3, 4, 0, 10]);
    expect(pageNumbers(6, 12)).toEqual([1, 0, 5, 6, 7, 0, 12]);
    expect(pageNumbers(12, 12)).toEqual([1, 0, 9, 10, 11, 12]);
    expect(appendPage([line(1), line(2)], [line(2), line(3)]).map((row) => row.lineId)).toEqual(["l1", "l2", "l3"]);
    expect(thresholdsProblem(90, { oneStar: 100, twoStars: 500, threeStars: 1500, fourStars: 3000, fiveStars: 6000 })).toBe("");
    expect(thresholdsProblem(3, { oneStar: 100, twoStars: 500, threeStars: 1500, fourStars: 3000, fiveStars: 6000 })).toContain("7");
    expect(thresholdsProblem(90, { oneStar: 100, twoStars: 50, threeStars: 1500, fourStars: 3000, fiveStars: 6000 })).toContain("نجمتان");
  });
});
