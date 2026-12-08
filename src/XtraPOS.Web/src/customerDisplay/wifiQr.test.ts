import { describe, expect, it } from "vitest";
import { wifiQrText } from "./customerDisplay";

describe("wifiQrText", () => {
  it("builds the standard wifi text and escapes special characters", () => {
    expect(wifiQrText("Shop", "12345678", "WPA")).toBe("WIFI:T:WPA;S:Shop;P:12345678;;");
    expect(wifiQrText("A;B", "p:a\"ss", "WPA")).toBe("WIFI:T:WPA;S:A\\;B;P:p\\:a\\\"ss;;");
    expect(wifiQrText("Open", "ignored", "nopass")).toBe("WIFI:T:nopass;S:Open;;");
  });
});
