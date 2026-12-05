import { cleanup, render, screen, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { DeviceSession } from "../types/setup";
import { InventoryScreen } from "./InventoryScreen";

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const device = {
  deviceId: "d1", businessId: "b", branchId: "br", stationId: "s", deviceName: "صندوق 1", deviceType: "POS", deviceToken: "token",
  registeredAt: "2026-01-01", businessName: "المتجر", branchName: "فرع نابلس", branchType: "Retail", stationName: "كاونتر 1", stationNumber: 1,
} as DeviceSession;

const reply = (body: unknown) => Promise.resolve({ ok: true, status: 200, json: async () => body });

const configuration = {
  businessDate: "2026-11-24", periodType: "AM", cutoff: "16:00", pageCount: 12, defaultPage: null, importantItems: 3, pageItems: [], customInventories: [],
};

const runHeader = {
  runId: "r1", shortageType: "Important", shortageTypeLabel: "نواقص الأصناف المهمة", supplyDays: 7, pages: [], status: "Draft",
  createdByName: "المشرف", createdAt: "2026-11-24T06:00:00Z", lastSavedAt: "2026-11-24T06:00:00Z", completedAt: null,
  itemCount: 1, processedCount: 0, mine: true, customInventoryName: null, manualFrom: null, manualTo: null,
  branches: [{ branchId: "br", branchName: "فرع نابلس", snapshotAt: "2026-11-24T05:59:00Z", stale: false }],
};

const runItem = {
  itemId: "i1", itemNumber: "650", itemName: "فحم سريع", totalNeed: 10, totalSurplus: 0, requiredQuantity: 10, balanceQuantity: 0,
  missingRate: false, missingQuantity: false, isProcessed: false, purchaseQuantity: null, warehouseQuantity: null, balanceDecision: null,
  deleteRequested: false, alreadySupplied: false, note: null, processedByName: null,
  branches: [{ branchId: "br", branchName: "فرع نابلس", currentQuantity: null, dailySalesRate: 2, target: 14, need: 10, surplus: 0 }],
};

const live = (branchId: string, quantity: number | null, counted: number | null) => ({
  branchId, branchName: "فرع نابلس", current: false, quantity, dailySalesRate: 2, snapshotAt: null,
  lastCountedQuantity: counted, lastCountedAt: counted === null ? null : "2026-12-02T21:41:00Z", lastCountedBy: counted === null ? null : "421600008",
  systemQuantityAtCount: counted === null ? null : 7, quantityBeforePosting: counted === null ? null : 7, quantityAfterPosting: counted,
  pendingCorrection: null, pendingSince: null, pendingExpected: null, pendingDelta: null,
});

function stub(calls: { method: string; url: string; body?: unknown }[], item: Record<string, unknown> = runItem) {
  vi.stubGlobal("fetch", vi.fn((url: string, init?: RequestInit) => {
    calls.push({ method: init?.method ?? "GET", url, body: init?.body ? JSON.parse(String(init.body)) : undefined });
    if (url.startsWith("/api/inventory/configuration")) return reply(configuration);
    if (url === "/api/shortages/options") {
      return reply({ branches: [{ branchId: "br", branchName: "فرع نابلس", current: true, lastPushAt: null, stale: false }], customInventories: [], users: [], draft: null, pageCount: 12 });
    }
    if (url === "/api/shortages/runs") return reply({ resumed: false, draft: runHeader });
    if (url === "/api/shortages/runs/r1") return reply({ run: runHeader, items: [item] });
    // فرعان بنفس الاسم على المركز: الأول بلا رصيد، والثاني صاحب الرصيد والجرد.
    if (url === "/api/shortages/items/i1/branches") return reply({ itemId: "i1", branches: [live("br", null, null), live("br2", 9, 9)] });
    if (url === "/api/shortages/items/i1/classification") {
      return init?.method === "PUT"
        ? reply({ itemId: "i1", itemNumber: "650", isImportant: false, inventoryPage: 3, supplyDays: 7 })
        : reply({ itemId: "i1", itemNumber: "650", isImportant: true, inventoryPage: null, supplyDays: 7 });
    }
    if (url === "/api/shortages/runs/r1/items/i1/quantity") return reply({ recalculated: true, isRequired: false, totalNeed: 0 });
    if (url === "/api/shortages/items/i1/corrections") return reply({ applied: true, pending: true });
    return reply({});
  }));
}

async function openRun(permissions: string[]) {
  render(<InventoryScreen session={device} permissions={permissions} onBack={() => undefined} />);
  await userEvent.click(screen.getByRole("button", { name: /^معالجة النواقص/ }));
  await userEvent.click(await screen.findByRole("button", { name: /^فرع نابلس/ }));
  await userEvent.click(screen.getByRole("button", { name: "متابعة" }));
  await userEvent.click(await screen.findByRole("button", { name: "الأصناف المهمة" }));
  await userEvent.click(screen.getByRole("button", { name: "تثبيت ومتابعة" }));
  return (await screen.findByText("فحم سريع")).closest("article") as HTMLElement;
}

describe("shortage item dialogs (owner notes 4 December)", () => {
  it("«الجرد» shows the counted branch's quantity, not «غير معروف», when a branch name is duplicated", async () => {
    stub([]);
    const row = await openRun(["Inventory.Count", "Shortages.Process"]);
    await userEvent.click(within(row).getByRole("button", { name: "الجرد" }));
    const dialog = screen.getByRole("dialog", { name: "الجرد" });
    expect(await within(dialog).findByText("الكمية الحالية: 9")).toBeTruthy();
    expect(within(dialog).getByText("تم الجرد: نعم")).toBeTruthy();
    expect(within(dialog).getByText("الكمية المعدودة: 9")).toBeTruthy();
    expect(within(dialog).queryByText(/غير معروف/)).toBeNull();
    await userEvent.click(within(dialog).getByRole("button", { name: "إغلاق" }));
    expect(screen.queryByRole("dialog")).toBeNull();
  });

  it("«تغيير التصنيف» shows the current class, says «لا يوجد تغيير», then saves the new page", async () => {
    const calls: { method: string; url: string; body?: unknown }[] = [];
    stub(calls);
    const row = await openRun(["Inventory.Count", "Shortages.Process", "Inventory.Classify"]);
    await userEvent.click(within(row).getByRole("button", { name: "تغيير التصنيف" }));
    const dialog = screen.getByRole("dialog", { name: "تغيير التصنيف" });
    expect(await within(dialog).findByText("التصنيف الحالي: مهم")).toBeTruthy();
    expect(within(dialog).getByText("لا يوجد تغيير")).toBeTruthy();
    await userEvent.click(within(dialog).getByRole("radio", { name: "صفحة 3" }));
    expect(within(dialog).queryByText("لا يوجد تغيير")).toBeNull();
    await userEvent.click(within(dialog).getByRole("button", { name: "تثبيت" }));
    expect(calls.find((call) => call.method === "PUT" && call.url.endsWith("/classification"))?.body)
      .toEqual({ isImportant: false, inventoryPage: 3, supplyDays: 7 });
    expect(await screen.findByText("تم تغيير التصنيف من مهم إلى صفحة 3")).toBeTruthy();
  });

  it("hides «تغيير التصنيف» without the classify permission", async () => {
    stub([]);
    const row = await openRun(["Inventory.Count", "Shortages.Process"]);
    expect(within(row).queryByRole("button", { name: "تغيير التصنيف" })).toBeNull();
  });

  it("«الكميات والمطلوب» shows the run branch figures and corrects with the shared quantity field", async () => {
    const calls: { method: string; url: string; body?: unknown }[] = [];
    stub(calls);
    const row = await openRun(["Inventory.Count", "Shortages.Process"]);
    await userEvent.click(within(row).getByRole("button", { name: "الكميات والمطلوب" }));
    const dialog = screen.getByRole("dialog", { name: "الكميات والمطلوب" });
    expect(within(dialog).getByText("المطلوب حسب الحساب")).toBeTruthy();
    expect(within(dialog).getByText("2 وحدة/يوم")).toBeTruthy();
    expect(await within(dialog).findByText("9")).toBeTruthy();
    await userEvent.click(within(dialog).getByRole("button", { name: "تصحيح فرع نابلس" }));
    const field = within(dialog).getByRole("textbox", { name: "الكمية الصحيحة فرع نابلس" }) as HTMLInputElement;
    expect(field.value).toBe("9");
    await userEvent.clear(field);
    await userEvent.type(field, "12");
    await userEvent.click(within(dialog).getByRole("button", { name: "زيادة" }));
    expect(field.value).toBe("13");
    await userEvent.click(within(dialog).getByRole("button", { name: "تثبيت" }));
    expect(calls.find((call) => call.url === "/api/shortages/items/i1/corrections")?.body)
      .toMatchObject({ branchId: "br2", quantity: 13, expectedQuantity: 9 });
    expect(calls.find((call) => call.url === "/api/shortages/runs/r1/items/i1/quantity")?.body).toEqual({ branchId: "br", quantity: 13 });
    expect(await screen.findAllByText("تم التصحيح. أصبح الصنف غير مطلوب فأُخفي من النواقص.")).toBeTruthy();
    expect(calls.filter((call) => call.url === "/api/shortages/runs/r1").length).toBeGreaterThan(1);
  });

  it("shows a classification load error inside the dialog and keeps «تثبيت» disabled", async () => {
    vi.stubGlobal("fetch", vi.fn((url: string) => {
      if (url === "/api/shortages/items/i1/classification") return Promise.resolve({ ok: false, status: 403, json: async () => ({ message: "ليست لديك صلاحية لهذه الشاشة." }) });
      if (url.startsWith("/api/inventory/configuration")) return reply(configuration);
      if (url === "/api/shortages/options") {
        return reply({ branches: [{ branchId: "br", branchName: "فرع نابلس", current: true, lastPushAt: null, stale: false }], customInventories: [], users: [], draft: null, pageCount: 12 });
      }
      if (url === "/api/shortages/runs") return reply({ resumed: false, draft: runHeader });
      if (url === "/api/shortages/runs/r1") return reply({ run: runHeader, items: [runItem] });
      return reply({});
    }));
    const row = await openRun(["Inventory.Count", "Shortages.Process", "Inventory.Classify"]);
    await userEvent.click(within(row).getByRole("button", { name: "تغيير التصنيف" }));
    const dialog = screen.getByRole("dialog", { name: "تغيير التصنيف" });
    expect((await within(dialog).findByRole("alert")).textContent).toBe("ليست لديك صلاحية لهذه الشاشة.");
    expect(within(dialog).getByText("التصنيف الحالي: تعذر التحميل")).toBeTruthy();
    expect((within(dialog).getByRole("button", { name: "تثبيت" }) as HTMLButtonElement).disabled).toBe(true);
  });

  it("«المخزن» uses the shared quantity field with «تثبيت» and «إلغاء»", async () => {
    const calls: { method: string; url: string; body?: unknown }[] = [];
    stub(calls);
    const row = await openRun(["Inventory.Count", "Shortages.Process"]);
    await userEvent.click(within(row).getByRole("button", { name: "المخزن" }));
    const dialog = screen.getByRole("dialog", { name: "المخزن" });
    expect(within(dialog).getByText("المطلوب: 10")).toBeTruthy();
    expect(await within(dialog).findByText("الكمية الحالية: 9")).toBeTruthy();
    const field = within(dialog).getByRole("textbox", { name: "الكمية من المخزن فرع نابلس" }) as HTMLInputElement;
    expect(field.value).toBe("10");
    await userEvent.click(within(dialog).getByRole("button", { name: "إنقاص" }));
    await userEvent.click(within(dialog).getByRole("button", { name: "تثبيت" }));
    expect(calls.find((call) => call.url === "/api/shortages/runs/r1/items/i1")?.body).toMatchObject({ warehouseQuantity: 9 });
  });

  it("filters the balance tab by «من / إلى» (owner, 5 December)", async () => {
    stub([], { ...runItem, isProcessed: true, balanceDecision: 3, note: "من فرع نابلس إلى فرع جنين" });
    await openRun(["Inventory.Count", "Shortages.Process"]).catch(() => undefined);
    await userEvent.click(await screen.findByRole("tab", { name: "موازنة" }));
    expect(await screen.findByText("650 · فحم سريع")).toBeTruthy();
    expect(screen.getByText("من: فرع نابلس")).toBeTruthy();
    await userEvent.selectOptions(screen.getByRole("combobox", { name: "إلى الفرع" }), "فرع نابلس");
    expect(screen.queryByText("650 · فحم سريع")).toBeNull();
    await userEvent.selectOptions(screen.getByRole("combobox", { name: "إلى الفرع" }), "");
    await userEvent.selectOptions(screen.getByRole("combobox", { name: "من الفرع" }), "فرع نابلس");
    expect(screen.getByText("650 · فحم سريع")).toBeTruthy();
  });
});
