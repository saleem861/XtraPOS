import { describe, expect, it } from "vitest";
import { fromMinor, money, toMinor } from "./money";

describe("portal money", () => {
  it("يعرض أصغر وحدة بلا كسور عائمة", () => {
    expect(money(120000, "ILS")).toBe("1,200 شيكل");
    expect(money(9950, "ILS")).toBe("99.50 شيكل");
    expect(money(-5, "USD", "en")).toBe("-0.05 USD");
  });

  it("يقرأ السعر المكتوب بدقة ويرفض غيره", () => {
    expect(toMinor("1,200")).toBe(120000);
    expect(toMinor("٩٩.٥")).toBe(9950);
    expect(toMinor("0.29")).toBe(29);
    for (const wrong of ["", "-5", "1.234", "abc", "1e3"]) expect(toMinor(wrong)).toBeNull();
    expect(fromMinor(9950)).toBe("99.50");
    expect(fromMinor(120000)).toBe("1200");
  });
});
