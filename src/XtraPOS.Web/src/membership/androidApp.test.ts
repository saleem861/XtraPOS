import { afterEach, describe, expect, it } from "vitest";
import { androidLinkTarget, androidStart } from "./androidApp";

const link = "XQ-abcdefghijklmnop1234";

afterEach(() => {
  localStorage.clear();
  sessionStorage.clear();
  window.history.replaceState(null, "", "/");
});

function open(url: string) {
  window.history.replaceState(null, "", url);
  return androidStart(window.location.pathname);
}

describe("VELLPOS android app start", () => {
  it("leaves the site alone in a browser", () => {
    expect(open("/")).toBeNull();
  });

  it("opens the membership page, also on a phone that holds an old membership card", () => {
    expect(open("/?apk=1")).toBe("member");
    expect(open("/")).toBe("member");
    expect(open("/membership/card")).toBeNull();
    localStorage.setItem("vellpos-wallet-card", "ticket");
    localStorage.setItem("vellpos-customer-app", "1");
    expect(open("/?apk=1")).toBe("member");
  });

  it("opens the shop program on a linked phone or a link QR", () => {
    open("/?apk=1");
    expect(open(`/?link=${link}`)).toBe("app");
    localStorage.setItem("xtrapos.centralHost.device", "{}");
    expect(open("/?apk=1")).toBe("app");
  });
});

describe("scanned codes", () => {
  it("accepts the add-phone code only, as a path of this site", () => {
    expect(androidLinkTarget(`https://evil.example/?link=${link}`)).toBe(`/?link=${link}`);
    expect(androidLinkTarget("https://wa.me/972593676848?text=VP-ABCDEFGH")).toBeNull();
    expect(androidLinkTarget("https://app.vellpos.com/membership/card/abcdefgh12")).toBeNull();
    expect(androidLinkTarget("7290000000000")).toBeNull();
  });
});
