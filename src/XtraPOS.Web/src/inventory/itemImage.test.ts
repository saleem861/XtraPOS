import { describe, expect, it } from "vitest";
import { fitImageSize } from "./itemImage";

describe("fitImageSize", () => {
  it("caps the longest side without stretching the other", () => {
    expect(fitImageSize(2400, 1200, 1200)).toEqual({ width: 1200, height: 600 });
    expect(fitImageSize(1200, 2400, 1200)).toEqual({ width: 600, height: 1200 });
    expect(fitImageSize(800, 600, 1200)).toEqual({ width: 800, height: 600 });
    expect(fitImageSize(2400, 1200, 240)).toEqual({ width: 240, height: 120 });
  });
});
