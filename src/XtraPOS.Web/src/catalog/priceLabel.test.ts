import { describe, expect, it } from "vitest";
import { priceLabel } from "./format";

describe("priceLabel", () => {
  it("shows the Arabic name with the code in brackets", () => {
    expect(priceLabel("ذهبي", "Price1")).toBe("ذهبي (Price1)");
    expect(priceLabel("السعر العادي", "Price0")).toBe("السعر العادي (Price0)");
  });

  it("shows the code alone when there is no separate name", () => {
    expect(priceLabel("Price0", "Price0")).toBe("Price0");
    expect(priceLabel("", "Dealer")).toBe("Dealer");
    expect(priceLabel(null, "Dealer")).toBe("Dealer");
  });
});
