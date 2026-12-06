import { describe, expect, it } from "vitest";
import {
  costFromTotal,
  exactSupplier,
  invoiceTotal,
  lineError,
  matchSuppliers,
  parseAmount,
  priceWarning,
  supplierKey,
  type DraftLine,
  type PurchaseItemInfo,
} from "./purchases";

const item: PurchaseItemInfo = {
  itemId: "i1", itemNumber: "100", itemName: "سكر", valid: true, ownerItemId: "i1", ownerItemNumber: "100", ownerItemName: "سكر",
  unitsPerItem: 1, currentCost: 9, onHand: 4, ownerOnHand: 4, salePrice: 10, lastCost: 9.5, lastSupplier: "الأمل", lastDate: "2026-11-01",
};

const line = (quantity: string, unitCost: string): DraftLine => ({ key: quantity + unitCost, item, quantity, unitCost });

describe("purchase rules (client)", () => {
  it("reads Arabic digits and decimal commas", () => {
    expect(parseAmount("١٢٫٥")).toBe(12.5);
    expect(parseAmount("3,25")).toBe(3.25);
    expect(parseAmount("abc")).toBeNull();
    expect(parseAmount("")).toBeNull();
  });

  it("totals lines and derives the cost from an edited total", () => {
    expect(invoiceTotal([line("2", "10.5"), line("3", "1")])).toBe(24);
    expect(costFromTotal("4", "10")).toBe("2.5");
    expect(costFromTotal("0", "10")).toBe("");
  });

  it("blocks a non-positive quantity and a negative cost but allows cost zero in a draft", () => {
    expect(lineError(line("0", "5"))).toMatch("الكمية");
    expect(lineError(line("2", "-1"))).toMatch("تكلفة");
    expect(lineError(line("2", "0"))).toBe("");
    expect(lineError(line("2", ""))).toBe("");
  });

  it("warns when the sale price is below the cost", () => {
    expect(priceWarning(line("1", "12"))).toMatch("أقل");
    expect(priceWarning(line("1", "8"))).toBe("");
  });

  it("matches suppliers without duplicates by spelling", () => {
    const suppliers = ["مؤسسة الأمل", "شركة النور"];
    expect(supplierKey(" مؤسسه  الامل ")).toBe(supplierKey("مؤسسة الأمل"));
    expect(exactSupplier(suppliers, "مؤسسه الامل")).toBe("مؤسسة الأمل");
    expect(exactSupplier(suppliers, "تاجر جديد")).toBeNull();
    expect(matchSuppliers(suppliers, "النو")).toEqual(["شركة النور"]);
  });
});
