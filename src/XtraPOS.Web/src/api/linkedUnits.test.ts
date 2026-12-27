import { describe, expect, it } from "vitest";
import { hasPricingChange, priceWarnings, suggestPrices, unitPrices, type LinkedUnit } from "./linkedUnits";

const unit = (itemId: string, pieces: number, retail: number | null, dealer: number | null, unitCost: number | null = null): LinkedUnit => ({
  itemId, itemNumber: itemId, itemName: itemId, pieces, isActive: true, unitCost,
  prices: [...(retail === null ? [] : [{ priceCode: "Price0", price: retail }]), ...(dealer === null ? [] : [{ priceCode: "Dealer", price: dealer }])],
});
const point = (cost: number | null, dealer: number | null, retail: number | null) => ({ cost, dealer, retail });

describe("suggestPrices", () => {
  it("moves the carton by the same percent, so its discount is kept", () => {
    // بعد حفظ الحبة من 10 إلى 12؛ الكرتونة 10 حبات وسعرها 95.
    const rows = suggestPrices([unit("piece", 1, 12, 8), unit("carton", 10, 95, 70)], "piece", point(6, 8, 10), point(6, 8, 12));
    expect(rows.map(({ unit: { itemId }, retail, dealer, changed }) => ({ itemId, retail, dealer, changed }))).toEqual([{ itemId: "carton", retail: 114, dealer: 70, changed: true }]);
  });

  it("prices a unit without prices by its piece count, in both directions", () => {
    expect(suggestPrices([unit("piece", 1, 12, 8), unit("carton", 10, null, null)], "piece", point(null, 8, 10), point(null, 8, 12))[0]).toMatchObject({ retail: 120, dealer: 80 });
    expect(suggestPrices([unit("piece", 1, null, null), unit("carton", 10, 100, null)], "carton", point(null, null, 90), point(null, null, 100))[0]).toMatchObject({ retail: 10, dealer: null });
  });

  it("raises every unit with the cost, and never lowers prices when the cost drops", () => {
    const units = [unit("piece", 1, 10, 8, 5.5), unit("carton", 10, 95, 70, 55)];
    expect(suggestPrices(units, "piece", point(5, 8, 10), point(5.5, 8, 10)).map(({ retail, dealer }) => [retail, dealer])).toEqual([[11, 9], [104.5, 77]]);
    expect(suggestPrices(units, "piece", point(6, 8, 10), point(5.5, 8, 10)).every((row) => !row.changed)).toBe(true);
  });

  it("keeps a tiny price instead of rounding it to zero", () => {
    expect(suggestPrices([unit("piece", 1, 0.2, null), unit("box", 10, 2.5, null)], "box", point(null, null, 2), point(null, null, 2.5))[0].retail).toBe(0.25);
  });

  it("asks only when a price or the cost changed", () => {
    expect(hasPricingChange(point(5, 8, 10), point(5, 8, 10))).toBe(false);
    expect(hasPricingChange(point(5, 8, 10), point(6, 8, 10))).toBe(true);
    expect(hasPricingChange(point(5, 8, 10), point(null, 8, 10))).toBe(false);
  });
});

describe("unitPrices", () => {
  it("recalculates the ladder and moves a manual step by the retail percent", () => {
    const carton = unit("carton", 10, 100, 40);
    // السلّم من 40 و100: المميز 85. البرونزي 90 معدّل يدوياً.
    carton.prices.push({ priceCode: "SpecialCustomer", price: 85 }, { priceCode: "Price3", price: 90 });
    const codes = new Set(["Price0", "Dealer", "SpecialCustomer", "Price3"]);
    expect(unitPrices(carton, 60, 120, codes)).toEqual([
      { priceCode: "Price0", price: 120 }, { priceCode: "Dealer", price: 60 }, { priceCode: "SpecialCustomer", price: 105 }, { priceCode: "Price3", price: 108 },
    ]);
    expect(unitPrices(carton, 40, 100, codes)).toContainEqual({ priceCode: "Price3", price: 90 });
  });
});

describe("priceWarnings", () => {
  it("warns below cost and when the carton is dearer than its pieces", () => {
    const piece = { itemId: "piece", pieces: 1, cost: 5, dealer: 4, retail: 10 };
    const carton = { itemId: "carton", pieces: 10, cost: 50, dealer: 40, retail: 101 };
    expect(priceWarnings(piece, [piece, carton])).toEqual([{ tone: "danger", text: "الجملة أقل من التكلفة" }]);
    expect(priceWarnings(carton, [piece, carton]).map((warning) => warning.tone)).toEqual(["danger", "warning"]);
    expect(priceWarnings({ ...carton, dealer: 55, retail: 95 }, [{ ...piece, dealer: 6 }, carton])).toEqual([]);
  });
});
