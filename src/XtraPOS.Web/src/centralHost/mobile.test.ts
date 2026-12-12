import { describe, expect, it } from "vitest";
import { isMobileDevice } from "./mobile";

describe("isMobileDevice", () => {
  it("phone stays mobile, tablet/iPad and desktop get full screens", () => {
    expect(isMobileDevice("android", 412)).toBe(true);
    expect(isMobileDevice("ios", 390)).toBe(true);
    expect(isMobileDevice("ios", 820)).toBe(false);
    expect(isMobileDevice("android", 800)).toBe(false);
    expect(isMobileDevice(null, 300)).toBe(false);
  });
});
