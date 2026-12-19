import { describe, expect, it } from "vitest";
import { parseDisplayCode } from "./displayScan";

describe("customer display code", () => {
  it("reads the till token and the minute stamp from the card link", () => {
    expect(parseDisplayCode("https://app.example.com/membership/card/AbC123_-xyz?s=0a1b2c3d4e")).toEqual({ token: "AbC123_-xyz", stamp: "0a1b2c3d4e" });
  });

  it("accepts the old counter link and a link without a stamp", () => {
    expect(parseDisplayCode("https://app.example.com/membership/counter/AbC123_-xyz")).toEqual({ token: "AbC123_-xyz", stamp: "" });
  });

  it("refuses anything that is not a till code", () => {
    expect(parseDisplayCode("9947030448800123456789018960231408")).toBeNull();
    expect(parseDisplayCode("https://app.example.com/membership/card")).toBeNull();
    expect(parseDisplayCode("WIFI:S:shop;T:WPA;P:secret;;")).toBeNull();
    expect(parseDisplayCode("")).toBeNull();
  });
});
