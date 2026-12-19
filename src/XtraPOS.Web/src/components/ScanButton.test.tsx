import { afterEach, describe, expect, it } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";
import { resetPhoneUi } from "../centralHost/mobile";
import { cleanScannedText } from "../scan/codeScanner";
import { ScanButton, ScanWrap } from "./ScanButton";

function setCamera(available: boolean) {
  Object.defineProperty(navigator, "mediaDevices", {
    configurable: true,
    value: available ? { getUserMedia: () => Promise.reject(new Error("test")) } : undefined,
  });
}

describe("ScanButton", () => {
  afterEach(() => { cleanup(); resetPhoneUi(null); setCamera(false); });

  it("is hidden outside the phone UI, and ScanWrap leaves the field untouched", () => {
    resetPhoneUi(false);
    setCamera(true);
    const { container } = render(<><ScanButton onScan={() => undefined} /><ScanWrap onScan={() => undefined}><input aria-label="رقم" /></ScanWrap></>);
    expect(screen.queryByRole("button", { name: "مسح باركود بالكاميرا" })).toBeNull();
    expect(container.querySelector(".scan-wrap")).toBeNull();
  });

  it("shows on the phone when the browser has a camera", () => {
    resetPhoneUi(true);
    setCamera(true);
    render(<ScanWrap onScan={() => undefined}><input aria-label="رقم" /></ScanWrap>);
    expect(screen.getAllByRole("button", { name: "مسح باركود بالكاميرا" })).toHaveLength(1);
  });

  it("is hidden on a phone browser without camera access", () => {
    resetPhoneUi(true);
    setCamera(false);
    render(<ScanButton onScan={() => undefined} />);
    expect(screen.queryByRole("button", { name: "مسح باركود بالكاميرا" })).toBeNull();
  });
});

describe("cleanScannedText", () => {
  it("trims and flattens line breaks", () => {
    expect(cleanScannedText("  6291041500213\r\n")).toBe("6291041500213");
    expect(cleanScannedText("a\nb")).toBe("a b");
  });
});
