import { cleanup, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { ItemCatalogClient } from "../catalog/types";
import { ItemStockDialog } from "./ItemFormDialogs";

afterEach(cleanup);

function catalog(quantity: { value: number }): ItemCatalogClient {
  return {
    loadItems: vi.fn(),
    loadDetail: vi.fn(),
    loadPrices: vi.fn(),
    loadUnits: vi.fn(),
    loadInventory: vi.fn(async () => ({
      branchReady: true,
      isDerived: false,
      baseQuantityFactor: 1,
      quantityState: "Known" as never,
      onHandQuantity: quantity.value,
    })),
    loadMovements: vi.fn(async () => []),
    loadStockBranches: vi.fn(async () => [
      { branchId: "b-store", branchName: "المخزن", isCurrent: true },
      { branchId: "b-shop", branchName: "المحل", isCurrent: false },
    ] as never),
    loadEditForm: vi.fn(async () => ({ prices: [], isAvailable: true, branchActive: true, canEditBranchState: false, canEditBranchPrice: false }) as never),
    saveMaster: vi.fn(),
    saveUnits: vi.fn(),
    saveDefaultPrice: vi.fn(),
    saveBranchPrice: vi.fn(),
    saveBranchState: vi.fn(),
    correctQuantity: vi.fn(async (_itemId: string, body: { quantity: number }) => { quantity.value = body.quantity; }),
  } as unknown as ItemCatalogClient;
}

describe("ItemStockDialog quantity correction", () => {
  it("is hidden without the permission", async () => {
    render(<ItemStockDialog catalog={catalog({ value: 362 })} itemId="i1" onClose={() => {}} />);
    await screen.findByText("362");
    expect(screen.queryByRole("button", { name: "تصحيح الكمية" })).toBeNull();
  });

  it("corrects the selected branch with a reason and reloads", async () => {
    const user = userEvent.setup();
    const quantity = { value: 362 };
    const api = catalog(quantity);
    render(<ItemStockDialog catalog={api} itemId="i1" canCorrectQuantity onClose={() => {}} />);
    await screen.findByText("362");
    await user.click(screen.getByRole("button", { name: "تصحيح الكمية" }));
    const amount = screen.getByLabelText("الكمية الصحيحة");
    await user.clear(amount);
    await user.type(amount, "350");
    expect(screen.getByText("نقص 12")).toBeTruthy();
    await user.click(screen.getByRole("button", { name: "حفظ التصحيح" }));
    expect(await screen.findByText("يرجى كتابة سبب التصحيح.")).toBeTruthy();
    expect(api.correctQuantity).not.toHaveBeenCalled();
    await user.type(screen.getByLabelText("سبب التصحيح"), "جرد يدوي");
    await user.click(screen.getByRole("button", { name: "حفظ التصحيح" }));
    await waitFor(() => expect(api.correctQuantity).toHaveBeenCalledTimes(1));
    const [itemId, body] = vi.mocked(api.correctQuantity!).mock.calls[0];
    expect(itemId).toBe("i1");
    expect(body).toMatchObject({ quantity: 350, reason: "جرد يدوي", branchId: "b-store" });
    expect(body.correctionId).toBeTruthy();
    expect(await screen.findByText("350")).toBeTruthy();
    expect(screen.getByRole("status").textContent).toContain("صُحّحت الكمية");
  });
});
