import { afterEach, describe, expect, it, vi } from "vitest";
import { customerAppKey, markCustomerPhone, opensCustomerCard } from "./customerApp";

function standalone(on: boolean) {
  vi.stubGlobal("matchMedia", (query: string) => ({ matches: on && query.includes("standalone"), media: query, addEventListener() {}, removeEventListener() {} }));
}

afterEach(() => {
  vi.unstubAllGlobals();
  localStorage.clear();
});

describe("customer phone home icon", () => {
  it("opens the card from / on an installed customer phone", () => {
    standalone(true);
    markCustomerPhone();
    expect(localStorage.getItem(customerAppKey)).toBe("1");
    expect(opensCustomerCard("/", "")).toBe(true);
    expect(opensCustomerCard("/", "?setup=1")).toBe(false);
    expect(opensCustomerCard("/membership/card", "")).toBe(false);
    expect(opensCustomerCard("/", "?link=XQ-abcdefghijklmnop")).toBe(false);
  });

  it("keeps setup in a browser tab", () => {
    standalone(false);
    markCustomerPhone();
    expect(opensCustomerCard("/", "")).toBe(false);
  });

  it("never marks or redirects a sale device", () => {
    standalone(true);
    localStorage.setItem("xtrapos.centralHost.device", "{}");
    markCustomerPhone();
    expect(localStorage.getItem(customerAppKey)).toBeNull();
    localStorage.setItem(customerAppKey, "1");
    expect(opensCustomerCard("/", "")).toBe(false);
    localStorage.removeItem("xtrapos.centralHost.device");
    localStorage.setItem("xtrapos.deviceMarker", "x");
    expect(opensCustomerCard("/", "")).toBe(false);
  });
});
