import { cleanup, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { InventoryItem, InventorySession } from "../api/inventory";
import type { DeviceSession } from "../types/setup";
import { refreshNavigation } from "../pwa/refreshPage";
import { RefreshButton } from "./RefreshButton";
import { InventoryScreen } from "./InventoryScreen";

/** الموبايل: شكل وسلوك تطبيق الجرد القديم (XtraPOS-Inventory-Web) مع قواعد المالك. */

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  window.localStorage.clear();
});

const session = {
  deviceId: "d1", businessId: "b", branchId: "br", stationId: "s", deviceName: "موبايل 4", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "فرع نابلس", branchType: "Retail", stationName: "موبايل 4", stationNumber: 4,
} as DeviceSession;

const openSession: InventorySession = {
  sessionId: "s1", inventoryType: "Important", inventoryTypeLabel: "جرد الأصناف المهمة", status: "Open", businessDate: "2026-12-03",
  startedAt: "2026-12-03T08:00:00Z", lastSavedAt: "2026-12-03T08:00:00Z", completedAt: null,
  totalItems: 2, countedItems: 0, uncountedItems: 2, postedItems: 0, pages: [],
};

function item(overrides: Partial<InventoryItem>): InventoryItem {
  return {
    sessionItemId: "l1", itemId: "i1", itemNumber: "650", itemName: "فحم سريع", isCounted: false, countedQuantity: null,
    countedAt: null, countedByName: null, posted: false, expectedQuantity: 5, difference: null, quantityAfterPosting: null,
    ...overrides,
  };
}

const ok = (body: unknown) => Promise.resolve({ ok: true, status: 200, json: async () => body });

function stubApi(lines: InventoryItem[]) {
  const bodies: { items: { itemId: string; quantity: number }[] }[] = [];
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    if (url.startsWith("/api/inventory/configuration")) {
      return ok({ businessDate: "2026-12-03", periodType: "AM", cutoff: "16:00", pageCount: 12, defaultPage: 7, importantItems: 2, pageItems: [] });
    }
    if (url.startsWith("/api/inventory/sessions/open")) return ok({ session: null });
    if (url === "/api/inventory/sessions") return ok({ session: openSession, resumed: false });
    if (url.includes("/items")) return ok({ session: openSession, items: lines });
    if (url.includes("/counts")) {
      const body = JSON.parse(String(init?.body)) as { items: { itemId: string; quantity: number }[] };
      bodies.push(body);
      const saved = body.items.map((entry) => ({ ...lines.find((line) => line.itemId === entry.itemId)!, isCounted: true, countedQuantity: entry.quantity }));
      return ok({ session: { ...openSession, countedItems: saved.length }, items: saved, rejected: [] });
    }
    return ok({});
  }));
  return bodies;
}

async function openImportantCount() {
  await userEvent.click(screen.getByRole("button", { name: /^الجرد/ }));
  await userEvent.click(await screen.findByRole("button", { name: /فرع نابلس/ }));
  const chosen = await screen.findByRole("group", { name: "تم اختيار الفرع" });
  expect(within(chosen).getByText("مرحباً سليم")).toBeTruthy();
  await userEvent.click(within(chosen).getByRole("button", { name: "متابعة" }));
  expect(screen.getByText("اختر نوع الجرد")).toBeTruthy();
  await userEvent.click(await screen.findByRole("button", { name: /جرد الأصناف المهمة/ }));
  const card = await screen.findByRole("group", { name: "تم اختيار نوع الجرد" });
  await vi.waitFor(() => expect(within(card).getByText("لا يوجد جرد مفتوح اليوم")).toBeTruthy());
  await userEvent.click(within(card).getByRole("button", { name: "جديد" }));
}

describe("InventoryScreen on the phone (legacy look)", () => {
  it("shows the legacy menu heading and the home / back bar", async () => {
    stubApi([]);
    render(<InventoryScreen session={session} permissions={["Inventory.Count"]} onBack={() => undefined} userName="سليم" phone />);
    expect(screen.getByText("القائمة الرئيسية")).toBeTruthy();
    expect(screen.getByText("مرحباً سليم")).toBeTruthy();
    expect(screen.queryByRole("button", { name: "الرئيسية" })).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: /^الجرد/ }));
    expect(await screen.findByText("اختر الفرع")).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "الرئيسية" }));
    expect(screen.getByText("القائمة الرئيسية")).toBeTruthy();
  });

  it("counts like the legacy app: centered header, two tabs, number above name, zero by default, next item marked without focus, blind for the cashier", async () => {
    const bodies = stubApi([item({ itemId: "i1", itemNumber: "650" }), item({ itemId: "i2", itemNumber: "224", itemName: "رأس أرجيلة", sessionItemId: "l2" })]);
    const { container } = render(<InventoryScreen session={session} permissions={["Inventory.Count"]} onBack={() => undefined} userName="سليم" phone />);
    await openImportantCount();

    const head = await vi.waitFor(() => {
      const found = container.querySelector(".inv-phone-head");
      if (!found) throw new Error("no head");
      return found as HTMLElement;
    });
    expect(within(head).getByText("فرع نابلس — جرد الأصناف المهمة")).toBeTruthy();
    expect(within(head).getByText("تم جرد 0 من 2 صنف · 0%")).toBeTruthy();
    expect(screen.getByRole("tab", { name: "الجرد الحالي" }).getAttribute("aria-selected")).toBe("true");
    expect(screen.getByRole("tab", { name: "تم الجرد" })).toBeTruthy();
    expect((screen.getByRole("button", { name: "تثبيت" }) as HTMLButtonElement).disabled).toBe(true);

    const first = await screen.findByRole("textbox", { name: "الكمية الفعلية فحم سريع" });
    const card = first.closest("article") as HTMLElement;
    const texts = [...card.querySelectorAll(".inv-card-number, .inv-card-name")].map((node) => node.textContent);
    expect(texts).toEqual(["650", "فحم سريع"]);
    expect(within(card).getByText("المعدود")).toBeTruthy();

    await userEvent.click(within(card).getByRole("button", { name: "حفظ" }));
    expect(screen.queryByRole("textbox", { name: "الكمية الفعلية فحم سريع" })).toBeNull();
    await vi.waitFor(() => expect(bodies[0]).toEqual({ items: [{ itemId: "i1", quantity: 0 }] }));
    const next = screen.getByRole("textbox", { name: "الكمية الفعلية رأس أرجيلة" });
    expect((next.closest("article") as HTMLElement).className).toContain("is-next");
    expect(document.activeElement).not.toBe(next);

    await userEvent.click(screen.getByRole("tab", { name: "تم الجرد" }));
    const counted = (await screen.findByText("650")).closest("article") as HTMLElement;
    expect(within(counted).getByText("المعدود: 0")).toBeTruthy();
    expect(within(counted).queryByText(/المفترض/)).toBeNull();
    expect(within(counted).getByRole("button", { name: "تعديل" })).toBeTruthy();
  });

  it("starts the secret items count from the type step, not from the custom list, and comes back to the type step", async () => {
    const started: string[] = [];
    vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
      if (url.startsWith("/api/inventory/configuration")) {
        return ok({
          businessDate: "2026-12-23", periodType: "AM", cutoff: "16:00", pageCount: 12, defaultPage: 7, importantItems: 2, pageItems: [],
          customInventories: [
            { customInventoryId: "c1", name: "جرد الفحم", items: 4 },
            { customInventoryId: "sec", name: "الأصناف السرية", items: 3, secret: true, branches: [{ branchName: "فرع نابلس", completed: false }] },
          ],
        });
      }
      if (url === "/api/inventory/sessions") {
        started.push(String(init?.body));
        return ok({ session: { ...openSession, inventoryType: "Custom" }, resumed: false });
      }
      if (url.includes("/items")) return ok({ session: openSession, items: [item({})] });
      return ok({});
    }));
    render(<InventoryScreen session={session} permissions={["Inventory.Count"]} onBack={() => undefined} userName="سليم" phone />);
    await userEvent.click(screen.getByRole("button", { name: /^الجرد/ }));
    await userEvent.click(await screen.findByRole("button", { name: /فرع نابلس/ }));
    await userEvent.click(within(await screen.findByRole("group", { name: "تم اختيار الفرع" })).getByRole("button", { name: "متابعة" }));

    expect((await screen.findByRole("button", { name: /جرد الأصناف السرية/ })).textContent).toContain("فرع نابلس (غير مكتمل)");
    await userEvent.click(screen.getByRole("button", { name: /^جرد يدوي/ }));
    await userEvent.click(await screen.findByRole("button", { name: /^الجرد المخصص/ }));
    expect(await screen.findByRole("button", { name: /جرد الفحم/ })).toBeTruthy();
    expect(screen.queryByRole("button", { name: /السرية/ })).toBeNull();
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));

    await userEvent.click(await screen.findByRole("button", { name: /جرد الأصناف السرية/ }));
    await screen.findByRole("textbox", { name: "الكمية الفعلية فحم سريع" });
    expect(started).toHaveLength(1);
    expect(started[0]).toContain("sec");
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));
    expect(await screen.findByText("اختر نوع الجرد")).toBeTruthy();
  });

  it("moves to the item right after the saved one and keeps it at the same place on the screen", async () => {
    stubApi(["i1", "i2", "i3", "i4"].map((id, index) => item({ itemId: id, sessionItemId: id, itemNumber: `10${index + 1}`, itemName: `صنف ${index + 1}` })));
    const { container } = render(<InventoryScreen session={session} permissions={["Inventory.Count"]} onBack={() => undefined} userName="سليم" phone />);
    await openImportantCount();
    const saved = (await screen.findByText("103")).closest("article") as HTMLElement;
    const list = container.querySelector(".inv-phone-list") as HTMLElement;
    list.scrollTop = 500;
    const rect = vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockImplementation(function (this: HTMLElement) {
      return { top: this.dataset.countCard === "i3" ? 300 : 340 } as DOMRect;
    });
    await userEvent.click(within(saved).getByRole("button", { name: "حفظ" }));
    rect.mockRestore();
    expect((screen.getByText("104").closest("article") as HTMLElement).className).toContain("is-next");
    expect((screen.getByText("101").closest("article") as HTMLElement).className).not.toContain("is-next");
    expect(list.scrollTop).toBe(540);

    // آخر صنف في القائمة: الذي قبله مباشرة، لا أول القائمة.
    await userEvent.click(within(screen.getByText("104").closest("article") as HTMLElement).getByRole("button", { name: "حفظ" }));
    expect((screen.getByText("102").closest("article") as HTMLElement).className).toContain("is-next");
  });

  it("«تحديث» in the header asks about a typed quantity, saves it, then reloads", async () => {
    const reload = vi.spyOn(refreshNavigation, "reload").mockImplementation(() => undefined);
    stubApi([item({ itemId: "i1", itemNumber: "650" }), item({ itemId: "i2", itemNumber: "224", itemName: "رأس أرجيلة", sessionItemId: "l2" })]);
    render(<><RefreshButton /><InventoryScreen session={session} permissions={["Inventory.Count"]} onBack={() => undefined} userName="سليم" phone /></>);
    await openImportantCount();
    await userEvent.type(await screen.findByRole("textbox", { name: "الكمية الفعلية رأس أرجيلة" }), "3");
    await userEvent.click(screen.getByRole("button", { name: "تحديث" }));
    const dialog = await screen.findByRole("dialog", { name: "العمل غير محفوظ" });
    expect(reload).not.toHaveBeenCalled();
    await userEvent.click(within(dialog).getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(reload).toHaveBeenCalledOnce());
    reload.mockRestore();
  });

  it("asks save / discard / cancel before leaving with a typed quantity", async () => {
    stubApi([item({ itemId: "i1", itemNumber: "650" }), item({ itemId: "i2", itemNumber: "224", itemName: "رأس أرجيلة", sessionItemId: "l2" })]);
    render(<InventoryScreen session={session} permissions={["Inventory.Count"]} onBack={() => undefined} userName="سليم" phone />);
    await openImportantCount();

    await userEvent.type(await screen.findByRole("textbox", { name: "الكمية الفعلية رأس أرجيلة" }), "3");
    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));
    const dialog = await screen.findByRole("dialog", { name: "العمل غير محفوظ" });
    expect(within(dialog).getByText("يوجد عمل غير محفوظ. ماذا تريد أن تفعل قبل المغادرة؟")).toBeTruthy();
    expect(within(dialog).getAllByRole("button").map((button) => button.textContent)).toEqual(["حفظ", "إهمال", "إلغاء"]);

    await userEvent.click(within(dialog).getByRole("button", { name: "إلغاء" }));
    expect(screen.getByRole("textbox", { name: "الكمية الفعلية رأس أرجيلة" })).toBeTruthy();

    await userEvent.click(screen.getByRole("button", { name: "رجوع" }));
    await userEvent.click(within(await screen.findByRole("dialog", { name: "العمل غير محفوظ" })).getByRole("button", { name: "إهمال" }));
    expect(await screen.findByRole("group", { name: "تم اختيار نوع الجرد" })).toBeTruthy();
  });

  it("shows the expected quantity and difference to a reviewer", async () => {
    stubApi([item({ itemId: "i1", itemNumber: "650", isCounted: true, countedQuantity: 4, difference: -1 })]);
    render(<InventoryScreen session={session} permissions={["Inventory.Count", "Inventory.Review"]} onBack={() => undefined} userName="سليم" phone />);
    await openImportantCount();
    await userEvent.click(await screen.findByRole("tab", { name: "تم الجرد" }));
    const counted = (await screen.findByText("650")).closest("article") as HTMLElement;
    expect(within(counted).getByText("المفترض: 5")).toBeTruthy();
    expect(within(counted).getByText(/الفارق:/)).toBeTruthy();
  });
});

describe("«الرئيسية» من كل شاشة (المالك 4 ديسمبر)", () => {
  it("returns to the first main menu from every inventory screen", async () => {
    const empty = {
      businessDate: "2026-12-03", periodType: "AM", cutoff: "16:00", pageCount: 12, defaultPage: 7, importantItems: 0, pageItems: [], customInventories: [],
      branches: [], suppliers: [], rows: [], sessions: [], items: [], requests: [], employees: [], users: [], audits: [], draft: null, session: null,
      counts: { purchase: 0, warehouse: 0, balance: 0, delete: 0, done: 0 }, from: "2026-12-01", to: "2026-12-03", count: 0,
    };
    vi.stubGlobal("fetch", vi.fn(() => Promise.resolve({ ok: true, status: 200, json: async () => empty })));
    const permissions = [
      "Inventory.Count", "Inventory.Define", "Shortages.Process", "Shortages.FollowUp", "Inventory.Classify",
      "Inventory.Review", "Shortages.Audit", "Shortages.Efficiency", "Shortages.Report",
    ];
    render(<InventoryScreen session={session} permissions={permissions} onBack={() => undefined} userName="سليم" phone />);
    const screens = ["تحديد جرد", "معالجة النواقص", "متابعة النواقص", "معالجة الأصناف", "تقرير الجرد", "التدقيق", "تقرير الكفاءة", "تقرير معالجة النواقص"];
    for (const name of screens) {
      await userEvent.click(screen.getByRole("button", { name: new RegExp(`^${name}`) }));
      await userEvent.click(await screen.findByRole("button", { name: "الرئيسية" }));
      expect(await screen.findByText("القائمة الرئيسية")).toBeTruthy();
      expect(screen.queryByRole("button", { name: "الرئيسية" })).toBeNull();
    }
  });
});
