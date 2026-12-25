import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import type { OfferItemInfo } from "../api/offers";
import type { CurrentUser, DeviceSession } from "../types/setup";
import { autoOfferName, offerFigures, OffersScreen, parseAmount } from "./OffersScreen";
import { HomeScreen } from "./HomeScreen";
import { SalesTargetsSettingsScreen } from "./SalesTargets";

const session = { deviceId: "d1", deviceToken: "t1", branchId: "b1", branchName: "الفرع الاول" } as DeviceSession;
const water: OfferItemInfo = { itemId: "i7", itemNumber: "7", itemName: "ماء", price: 4, cost: 1, weighed: false };
const soda: OfferItemInfo = { itemId: "i8", itemNumber: "8", itemName: "صودا", price: 5, cost: 2, weighed: false };
const ounce: OfferItemInfo = { itemId: "i1360", itemNumber: "1360", itemName: "معسل فرنسي", price: 40, cost: 23, weighed: true };

const config = {
  today: "2026-12-25",
  seeProfit: true,
  branches: [{ branchId: "b1", branchName: "الفرع الاول" }, { branchId: "b2", branchName: "الفرع الثاني" }],
  offers: [
    { offerId: "o1", name: "عرض الفحم", price: 15, maxPerSale: null, startDate: "2026-12-20", endDate: "2027-01-05", isActive: true, branches: [], components: [{ quantity: 2, items: [{ ...water, itemName: "فحم" }] }], createdByName: null, updatedByName: null },
    { offerId: "o2", name: "عرض قديم", price: 5, maxPerSale: null, startDate: "2026-11-20", endDate: "2026-12-05", isActive: true, branches: [], components: [{ quantity: 2, items: [soda] }], createdByName: null, updatedByName: null },
  ],
};

function reply(body: unknown, status = 200) {
  return Promise.resolve(new Response(JSON.stringify(body), { status }));
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe("offer form rules", () => {
  it("reads amounts and names the offer", () => {
    expect(parseAmount("٠.٢٥", 3)).toBe(0.25);
    expect(parseAmount("0", 2)).toBeNull();
    expect(parseAmount("1.005", 2)).toBeNull();
    expect(autoOfferName([{ quantity: "3", items: [water] }])).toBe("3 × ماء");
    expect(autoOfferName([{ quantity: "1", items: [ounce] }, { quantity: "2", items: [water] }])).toBe("معسل فرنسي + 2 × ماء");
  });

  it("shows the least saving and profit when a part accepts several items", () => {
    expect(offerFigures([{ quantity: 3, items: [water] }], 10)).toEqual({ regular: 12, saving: 2, profit: 7 });
    expect(offerFigures([{ quantity: 3, items: [water, soda] }], 10)).toEqual({ regular: 12, saving: 2, profit: 4 });
    expect(offerFigures([{ quantity: 1, items: [{ ...water, cost: null }] }], 3)).toEqual({ regular: 4, saving: 1, profit: null });
    expect(offerFigures([], 10)).toEqual({ regular: null, saving: null, profit: null });
  });
});

describe("OffersScreen", () => {
  function open() {
    const bodies: unknown[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      const path = decodeURIComponent(String(url));
      if (path.startsWith("/api/offers/items")) return reply({ items: path.endsWith("=7") ? [water] : path.endsWith("=8") ? [soda] : [ounce] });
      if (path.startsWith("/api/offers/report")) {
        const line = { name: "الثلاثة بعشرة", count: 12, invoices: 9, sales: 120, discount: 24, profit: 84, chances: 30, rate: 30 };
        return reply({ from: "2026-12-12", to: "2026-12-25", seeProfit: true, offers: [{ offerId: "o1", startDate: null, endDate: null, price: 10, isActive: true, total: line, sellers: [{ ...line, name: "سامي", count: 4 }, { ...line, name: "علي", count: 8 }], branches: [{ ...line, name: "الفرع الاول" }] }] });
      }
      if (init?.method === "POST") bodies.push(JSON.parse(String(init.body)));
      return reply(config);
    }));
    render(<OffersScreen session={session} onBack={() => undefined} />);
    return bodies;
  }

  it("saves «three for ten» on one item with an automatic name", async () => {
    const bodies = open();
    expect(await screen.findByText("عرض الفحم")).toBeTruthy();
    expect(screen.getByText("موقوفة ومنتهية (1)")).toBeTruthy();
    await userEvent.type(screen.getByLabelText("بحث الصنف"), "7{Enter}");
    const quantity = await screen.findByLabelText("كمية ماء");
    await userEvent.click(screen.getByRole("button", { name: "زيادة الكمية" }));
    await userEvent.click(screen.getByRole("button", { name: "زيادة الكمية" }));
    expect(quantity).toHaveProperty("value", "3");
    await userEvent.type(screen.getByLabelText("سعر العرض"), "12");
    expect(screen.getByText(/ليس أقل من السعر العادي/)).toBeTruthy();
    await userEvent.clear(screen.getByLabelText("سعر العرض"));
    await userEvent.type(screen.getByLabelText("سعر العرض"), "١٠");
    expect(screen.queryByText(/ليس أقل من السعر العادي/)).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "حفظ العرض" }));
    expect(await screen.findByText(/تم حفظ العرض/)).toBeTruthy();
    expect(bodies[0]).toEqual({ offerId: null, name: "3 × ماء", price: 10, components: [{ quantity: 3, itemIds: ["i7"] }], branchIds: [], maxPerSale: null, startDate: "2026-12-25", endDate: "2027-01-08", isActive: true });
  });

  it("builds a bundle of several items with an alternative and one branch", async () => {
    const bodies = open();
    await screen.findByText("عرض الفحم");
    const search = screen.getByLabelText("بحث الصنف");
    await userEvent.type(search, "1300{Enter}");
    expect(await screen.findByText(/يشمل ما يُوزن بالميزان/)).toBeTruthy();
    await userEvent.type(search, "7{Enter}");
    await screen.findByLabelText("كمية ماء");
    await userEvent.type(search, "7{Enter}");
    expect(await screen.findByText(/موجود في العرض/)).toBeTruthy();
    await userEvent.clear(search);
    await userEvent.click(screen.getAllByRole("button", { name: "صنف بديل (أو)" })[1]!);
    await userEvent.type(search, "8{Enter}");
    expect(await screen.findByText("أو")).toBeTruthy();
    await userEvent.type(screen.getByLabelText("سعر العرض"), "42");
    await userEvent.type(screen.getByLabelText("اسم العرض"), "فرنسي وشراب");
    await userEvent.click(within(screen.getByLabelText("الفروع")).getByRole("button", { name: "الفرع الثاني" }));
    await userEvent.click(screen.getByRole("button", { name: "حفظ العرض" }));
    await screen.findByText(/تم حفظ العرض/);
    expect(bodies[0]).toMatchObject({ name: "فرنسي وشراب", price: 42, branchIds: ["b2"], components: [{ quantity: 1, itemIds: ["i1360"] }, { quantity: 1, itemIds: ["i7", "i8"] }] });
  });

  it("measures each offer by seller and branch", async () => {
    open();
    await userEvent.click(screen.getByRole("tab", { name: "الأداء" }));
    expect(await screen.findByText("الثلاثة بعشرة")).toBeTruthy();
    expect(screen.getByText("من 30 فاتورة فيها صنف منه")).toBeTruthy();
    const names = within(screen.getByRole("table", { name: "العرض حسب البائع" })).getAllByRole("row").slice(1).map((row) => row.firstChild?.textContent);
    expect(names).toEqual(["علي", "سامي"]);
  });
});

describe("offer target", () => {
  it("saves «عدد العروض المبيوعة» for one offer", async () => {
    const bodies: unknown[] = [];
    vi.stubGlobal("fetch", vi.fn((_url: string, init?: RequestInit) => {
      if (init?.method === "POST") bodies.push(JSON.parse(String(init.body)));
      return reply({ today: "2026-12-25", eveningStart: "16:00", targets: [], employees: [], offers: [{ offerId: "o1", name: "عرض الفحم", startDate: "2026-12-20", endDate: "2027-01-05" }] });
    }));
    render(<SalesTargetsSettingsScreen session={session} onBack={() => undefined} />);
    await userEvent.click(await screen.findByRole("radio", { name: /عدد العروض المبيوعة/ }));
    const select = await screen.findByLabelText("العرض") as HTMLSelectElement;
    expect([...select.options].map((option) => option.textContent)).toEqual(["كل العروض", "عرض الفحم"]);
    await userEvent.selectOptions(select, "o1");
    await userEvent.type(screen.getByLabelText("قيمة الهدف"), "10");
    await userEvent.click(screen.getByRole("button", { name: "حفظ الهدف" }));
    await screen.findByText(/تم حفظ الهدف/);
    expect(bodies[0]).toMatchObject({ metric: "OfferCount", offerId: "o1", targetValue: 10 });
  });
});

describe("«العروض والحزم» cards", () => {
  it.each(["الإعدادات", "الأصناف"])("opens from %s and returns to it", async (menu) => {
    vi.stubGlobal("fetch", vi.fn((url: string) => (String(url).startsWith("/api/offers") ? reply(config) : reply({}))));
    const user = { userId: "u1", username: "u", displayName: "المدير", branchName: "الفرع الاول", stationName: "كاونتر", deviceName: "PC", roles: [], permissions: ["System.Administer", "Items.View"] } as unknown as CurrentUser;
    render(<HomeScreen session={session} user={user} pending={false} onLogout={() => undefined} onReset={() => undefined} />);
    const label = new RegExp(`^${menu}`);
    await userEvent.click((await screen.findAllByRole("button", { name: label }))[0]!);
    await userEvent.click(await screen.findByRole("button", { name: /العروض والحزم/ }));
    expect(await screen.findByText("عرض الفحم")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));
    expect(await screen.findByRole("button", { name: /العروض والحزم/ })).toBeTruthy();
  });
});
