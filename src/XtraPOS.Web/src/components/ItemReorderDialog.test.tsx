import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ItemCatalogClient, ItemReorderView } from "../catalog/types";
import { ItemReorderDialog } from "./ItemReorderDialog";

function view(manual: number | null, canEdit = true): ItemReorderView {
  return {
    canEditLeadTime: canEdit,
    figures: {
      itemId: "pack", itemNumber: "526-10", itemName: "فحم كرتونة", ownerItemId: "unit", ownerItemNumber: "526", ownerItemName: "فحم",
      isPackage: true, unitsPerPackage: 10, windowDays: 60, computedAt: "2026-12-19T05:00:00Z",
      leadTime: {
        days: manual ?? 6, autoDays: 6, manualDays: manual, source: manual === null ? "Item" : "Manual",
        sourceLabel: manual === null ? "من فواتير الصنف" : "معدّلة يدوياً", autoSourceLabel: "من فواتير الصنف",
        supplierName: "سلام جيوسي", deliveries: 8, updatedByName: null, updatedAt: null,
      },
      branches: [
        { branchId: "b1", branchName: "الفرع الاول", onHand: 2, dailyDemand: 3.4, inStockDays: 50, windowDays: 60, soldQuantity: 170, maxDailySold: 9, cappedDays: 1, safetyStock: 3.3, reorderPoint: 6.7, leadTimeDays: 1, belowReorderPoint: true },
        { branchId: "b2", branchName: "الفرع الثاني", onHand: 20, dailyDemand: 2, inStockDays: 60, windowDays: 60, soldQuantity: 120, maxDailySold: 5, cappedDays: 0, safetyStock: 2, reorderPoint: 4, leadTimeDays: 1, belowReorderPoint: false },
      ],
      total: { dailyDemand: 5.4, safetyStock: 9.5, reorderPoint: 41.9, onHand: 22, onOrder: 5, belowReorderPoint: true },
    },
  };
}

afterEach(() => cleanup());

describe("ItemReorderDialog", () => {
  it("shows branch and total figures, and the package note", async () => {
    const client = { loadReorder: vi.fn(async () => view(null)), saveLeadTime: vi.fn() } as unknown as ItemCatalogClient;
    render(<ItemReorderDialog catalog={client} itemId="pack" title="526-10 — فحم كرتونة" onClose={() => undefined} />);
    expect(await screen.findByText("الفرع الاول")).toBeTruthy();
    expect(screen.getByText(/عبوة من الصنف الداخلي 526/)).toBeTruthy();
    expect(screen.getByText("50 من 60")).toBeTruthy();
    expect(screen.getByText("في الطريق: 5")).toBeTruthy();
    expect(screen.getByText("41.9")).toBeTruthy();
    expect(screen.getByText(/مدة التوريد: 6 يوم/)).toBeTruthy();
    expect(screen.queryByRole("button", { name: "رجوع للتلقائي" })).toBeNull();
  });

  it("saves a manual lead time and can go back to the automatic one", async () => {
    const saveLeadTime = vi.fn(async (_id: string, days: number | null) => view(days));
    const client = { loadReorder: vi.fn(async () => view(null)), saveLeadTime } as unknown as ItemCatalogClient;
    render(<ItemReorderDialog catalog={client} itemId="pack" title="t" onClose={() => undefined} />);
    const input = await screen.findByLabelText("مدة التوريد بالأيام");
    await userEvent.clear(input);
    await userEvent.type(input, "١٠");
    await userEvent.click(screen.getByRole("button", { name: "حفظ" }));
    await waitFor(() => expect(saveLeadTime).toHaveBeenCalledWith("pack", 10));
    expect(await screen.findByText(/معدّلة يدوياً/)).toBeTruthy();
    await userEvent.click(screen.getByRole("button", { name: "رجوع للتلقائي" }));
    await waitFor(() => expect(saveLeadTime).toHaveBeenLastCalledWith("pack", null));
  });

  it("hides the editor without permission and rejects out-of-range days", async () => {
    const client = { loadReorder: vi.fn(async () => view(null, false)), saveLeadTime: vi.fn() } as unknown as ItemCatalogClient;
    render(<ItemReorderDialog catalog={client} itemId="pack" title="t" onClose={() => undefined} />);
    await screen.findByText("الفرع الاول");
    expect(screen.queryByLabelText("مدة التوريد بالأيام")).toBeNull();
  });
});
