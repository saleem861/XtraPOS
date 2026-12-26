import { describe, expect, it } from "vitest";
import vectors from "../../../../tests/fixtures/bundle-offers.json";
import { checkoutBody } from "../api/checkout";
import { addFixedLine, addVariableLine, cartTotals, clearCart, createCart, overrideUnitPrice, updateFixedQuantity, type CartScope, type FixedQuote, type VariableQuote } from "./model";
import { applyOffers, componentLabel, evaluateOffers, offerHint, type OfferLine, type SaleOffer } from "./offers";
import { buildA4Document } from "./saleA4";
import { offlineCompletedSale } from "../offline/offlineSale";

const scope: CartScope = { businessId: "b", branchId: "br", stationId: "s", deviceId: "d", userId: "u" };
const when = new Date("2026-12-25T10:00:00Z");
const id = (value: string) => `00000000-0000-0000-0000-${value.padStart(12, "0")}`;

const quote = (number: string, price: string): FixedQuote => ({
  itemId: id(number), itemNumber: number, itemName: `صنف ${number}`, priceTypeId: "p", priceTypeCode: "Price0", basePrice: price, unitPrice: price, priceSource: "SharedDefault", pricingResolvedAt: "",
});
const scaleQuote: VariableQuote = {
  referenceItemId: id("1300"), referenceItemNumber: "1300", referenceItemName: "فرنسي", stockOwnerItemId: id("1360"), stockOwnerItemNumber: "1360",
  enteredScaleValue: "45", referenceBasePrice: "180", referencePriceSource: "SharedDefault", weightKg: "0.25", weightGrams: "250", stockOwnerConversionFactor: "4",
  projectedStockOwnerQuantity: "1", variableValueDiscountPercent: "0", rawDiscountedValue: "45", finalSellingPrice: "45", roundingPolicy: "", projectedCost: null, costSource: "", branchId: "br", pricingResolvedAt: "",
};
const offer = (value: Partial<SaleOffer>): SaleOffer => ({ offerId: id("1"), name: "الثلاثة بعشرة", price: 10, maxPerSale: null, startDate: "2026-12-20", endDate: "2026-12-31", components: [{ quantity: 3, items: [{ itemId: id("7"), itemNumber: "7", itemName: "ماء" }] }], ...value });
const duo = offer({ offerId: id("2"), name: "فرنسي وفحم", price: 40, components: [{ quantity: 1, items: [{ itemId: id("1360"), itemNumber: "1360", itemName: "فرنسي وقية" }] }, { quantity: 1, items: [{ itemId: id("526"), itemNumber: "526", itemName: "فحم" }] }] });

describe("evaluateOffers (نفس نتائج الخادم)", () => {
  for (const vector of vectors) {
    it(vector.name, () => {
      const result = evaluateOffers(vector.offers as SaleOffer[], vector.lines as OfferLine[]);
      expect(result.offers.map((entry) => ({ offerId: entry.offer.offerId, count: entry.count, discount: entry.discount, lines: entry.lines }))).toEqual(vector.expected);
    });
  }
});

describe("applyOffers", () => {
  it("يخصم من الإجمالي ويبقي أسعار الأسطر، ويرسله مع البيع", () => {
    const cart = applyOffers(addFixedLine(createCart(scope, id("99")), quote("7", "4"), "3"), [offer({})], when);
    expect(cart.lines[0]!.lineTotal).toBe("12");
    expect(cartTotals(cart).total).toBe("10");
    expect(JSON.parse(checkoutBody(cart, [])).offers).toEqual([{ offerId: id("1"), count: 1, discount: 2 }]);
    expect(buildA4Document({ cart, businessName: "", branchName: "", cashierName: "", customerNumber: null, customerName: null })!.lines[1]).toMatchObject({ name: "عرض: الثلاثة بعشرة", quantity: "1", total: "-2" });
    // دون اتصال: الإجمالي المقبوض هو نفسه.
    expect(offlineCompletedSale(cart, [{ method: "Cash", amount: "10", tenderedAmount: "10", clientPaymentKey: "k" }], 5).total).toBe("10");
    expect(cartTotals(clearCart(cart)).total).toBe("0");
  });

  it("يزول حين تنقص الكمية أو يُعدَّل السعر يدوياً أو ينتهي العرض، وبلا عروض لا يتغيّر طلب البيع", () => {
    const cart = applyOffers(addFixedLine(createCart(scope), quote("7", "4"), "3"), [offer({})], when);
    expect(applyOffers(updateFixedQuantity(cart, cart.lines[0]!.cartLineId, "2"), [offer({})], when).offers).toEqual([]);
    expect(cartTotals(applyOffers(overrideUnitPrice(cart, cart.lines[0]!.cartLineId, "3.8"), [offer({})], when)).total).toBe("11.4");
    const ended = applyOffers(cart, [offer({})], new Date("2027-01-01T10:00:00Z"));
    expect(cartTotals(ended).total).toBe("12");
    expect(checkoutBody(ended, [])).not.toContain("offers");
  });

  it("آخر يوم بتوقيت المحل: يعمل حتى منتصف الليل في الخليل", () => {
    const cart = addFixedLine(createCart(scope), quote("7", "4"), "3");
    expect(applyOffers(cart, [offer({})], new Date("2026-12-31T21:30:00Z")).offers).toHaveLength(1);
    expect(applyOffers(cart, [offer({})], new Date("2026-12-31T22:30:00Z")).offers ?? []).toHaveLength(0);
  });

  it("زبون سعره الخاص يساوي سعر الحزمة: تُحسب للبائع بلا خصم ولا سطر على الفاتورة", () => {
    const cart = applyOffers(addFixedLine(addFixedLine(createCart(scope, id("99")), quote("1360", "33")), quote("526", "7")), [duo], when);
    expect(cartTotals(cart).total).toBe("40");
    expect(JSON.parse(checkoutBody(cart, [])).offers).toEqual([{ offerId: duo.offerId, count: 1, discount: 0 }]);
    expect(buildA4Document({ cart, businessName: "", branchName: "", cashierName: "", customerNumber: null, customerName: null })!.lines).toHaveLength(2);
    // أرخص من العرض: يبقى بسعره وليس عرضاً.
    const cheaper = applyOffers(addFixedLine(addFixedLine(createCart(scope), quote("1360", "30")), quote("526", "7")), [duo], when);
    expect(cheaper.offers ?? []).toEqual([]);
  });

  it("المعسل بالميزان مع الفحم يصير بسعر الحزمة", () => {
    const cart = applyOffers(addFixedLine(addVariableLine(createCart(scope), scaleQuote), quote("526", "8")), [duo], when);
    expect(cartTotals(cart).total).toBe("40");
    expect(cart.offers![0]!.lineIds).toHaveLength(2);
  });
});

describe("offerHint", () => {
  it("المعسل موجود: ينقص الفحم، ويُضاف بضغطة", () => {
    const hint = offerHint(addVariableLine(createCart(scope), scaleQuote), [duo], when)!;
    expect(hint.missing.map(componentLabel)).toEqual(["1 × فحم"]);
    expect(hint.addItem).toEqual({ itemNumber: "526", quantity: 1 });
  });

  it("الثلاثة بعشرة: بعد أول قطعة ينقص اثنتان، وبعد اكتمال العرض لا تنبيه", () => {
    const one = addFixedLine(createCart(scope), quote("7", "4"));
    expect(offerHint(one, [offer({})], when)?.addItem).toEqual({ itemNumber: "7", quantity: 2 });
    expect(offerHint(addFixedLine(one, quote("7", "4"), "2"), [offer({})], when)).toBeNull();
    expect(offerHint(createCart(scope), [offer({})], when)).toBeNull();
  });

  it("وزنة صغيرة من المعسل وحدها لا تُظهر تنبيهاً", () => {
    const small = { ...scaleQuote, enteredScaleValue: "10", projectedStockOwnerQuantity: "0.2222", finalSellingPrice: "10" };
    expect(offerHint(addVariableLine(createCart(scope), small), [duo], when)).toBeNull();
  });
});
