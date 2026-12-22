import { afterEach, describe, expect, it } from "vitest";
import { androidScanTarget, androidStart } from "./androidApp";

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

  it("asks a new phone to scan and stays in app mode afterwards", () => {
    expect(open("/?apk=1")).toBe("start");
    expect(open("/")).toBe("start");
    expect(open("/membership/card")).toBeNull();
  });

  it("opens the saved card, and the scanner on request", () => {
    localStorage.setItem("vellpos-wallet-card", "ticket");
    expect(open("/?apk=1")).toBe("card");
    expect(open("/?apk=1&scan=1")).toBe("start");
    expect(open("/?apk=1&staff=1")).toBe("staff");
  });

  it("opens the shop program on a linked phone or a link QR, even with a card saved", () => {
    localStorage.setItem("vellpos-wallet-card", "ticket");
    open("/?apk=1");
    expect(open(`/?link=${link}`)).toBe("app");
    localStorage.setItem("xtrapos.centralHost.device", "{}");
    expect(open("/?apk=1")).toBe("app");
  });
});

describe("scanned codes", () => {
  it("accepts shop display and employee link codes only, as paths of this site", () => {
    expect(androidScanTarget("https://app.vellpos.com/membership/card/abcdefgh12?s=0a1b")).toBe("/membership/card/abcdefgh12?s=0a1b");
    expect(androidScanTarget("https://app.vellpos.com/membership/enroll/abcdefgh12")).toBe("/membership/enroll/abcdefgh12");
    expect(androidScanTarget(`https://evil.example/?link=${link}`)).toBe(`/?link=${link}`);
    expect(androidScanTarget("https://evil.example/login")).toBeNull();
    expect(androidScanTarget("7290000000000")).toBeNull();
  });
});
