import { describe, expect, it } from "vitest";
import { PHOTO_BASE64_LIMIT, smallEnough } from "./taskMedia";

describe("task photo size", () => {
  it("keeps the best quality when the photo already fits", () => {
    const tried: number[][] = [];
    expect(smallEnough((side, quality) => { tried.push([side, quality]); return "x".repeat(1000); })).toHaveLength(1000);
    expect(tried).toEqual([[1600, 0.8]]);
  });

  it("steps down until the photo fits under the server's request limit", () => {
    const tried: number[][] = [];
    // صورة مزدحمة: حجمها يتبع المساحة والجودة.
    const data = smallEnough((side, quality) => { tried.push([side, quality]); return "x".repeat(Math.round(side * side * quality * 0.9)); });
    expect(data.length).toBeLessThanOrEqual(PHOTO_BASE64_LIMIT);
    expect(tried.length).toBeGreaterThan(1);
    expect(tried.at(-1)![0]).toBeLessThan(1600);
  });
});
