import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { AndroidMemberPage } from "./AndroidMemberPage";
import { memberCardsKey } from "../membership/memberOtp";

let onScan: (text: string) => void = () => undefined;
let reachable = true;
vi.mock("./ScanButton", () => ({ CodeScannerOverlay: (props: { onScan: (text: string) => void }) => { onScan = props.onScan; return <div>scanner</div>; } }));
vi.mock("../scan/codeScanner", () => ({ cameraAvailable: () => true, preloadScanner: () => Promise.resolve() }));
vi.mock("../membership/memberOtp", async (original) => ({
  ...await original<typeof import("../membership/memberOtp")>(),
  siteReachable: () => Promise.resolve(reachable),
  memberMessageLink: () => Promise.resolve("https://wa.me/972500000000?text=ready"),
  memberOtp: () => Promise.resolve("931454"),
}));

const shop = "https://wa.me/972500000000?text=" + encodeURIComponent("كود التحقق VP-ABCDEFGH");
const card = { business: "b1", shop: "عالم التجربة", phone: "0591111111", key: "a2V5" };

beforeEach(() => { reachable = true; });
afterEach(() => { cleanup(); localStorage.clear(); });

async function scan(text: string) {
  fireEvent.click(screen.getByRole("button", { name: "مسح رمز المحل" }));
  await act(async () => { onScan(text); });
}

describe("AndroidMemberPage", () => {
  it("offers the ready WhatsApp message when the phone is online", async () => {
    render(<AndroidMemberPage navigate={vi.fn()} />);
    await scan(shop);
    expect((await screen.findByRole("link", { name: "فتح واتساب" })).getAttribute("href")).toBe("https://wa.me/972500000000?text=ready");
  });

  it("shows the OTP when the phone is offline", async () => {
    reachable = false;
    localStorage.setItem(memberCardsKey, JSON.stringify([card]));
    render(<AndroidMemberPage navigate={vi.fn()} />);
    await scan(shop);
    expect(await screen.findByLabelText("رمز OTP 931454")).toBeTruthy();
    expect(screen.getByText("عالم التجربة")).toBeTruthy();
  });

  it("asks which shop when the customer has more than one", async () => {
    localStorage.setItem(memberCardsKey, JSON.stringify([card, { ...card, business: "b2", shop: "محل ثان" }]));
    render(<AndroidMemberPage navigate={vi.fn()} />);
    fireEvent.click(screen.getByRole("button", { name: "رمز OTP بلا إنترنت" }));
    fireEvent.click(screen.getByRole("button", { name: "محل ثان" }));
    expect(await screen.findByLabelText("رمز OTP 931454")).toBeTruthy();
  });

  it("says the first time needs internet, and refuses other codes", async () => {
    reachable = false;
    render(<AndroidMemberPage navigate={vi.fn()} />);
    await scan("7290000000000");
    expect(screen.getByRole("alert").textContent).toContain("ليس رمز المحل");
    await scan(shop);
    expect(await screen.findByText("أول مرة تحتاج إنترنت")).toBeTruthy();
  });

  it("keeps the staff entry, also for a staff code scanned here", async () => {
    const navigate = vi.fn();
    render(<AndroidMemberPage navigate={navigate} />);
    await scan("https://app.vellpos.com/?link=XQ-abcdefghijklmnop");
    expect(navigate).toHaveBeenCalledWith("/?link=XQ-abcdefghijklmnop");
    fireEvent.click(screen.getByRole("button", { name: "دخول الموظفين" }));
    expect(screen.getByRole("button", { name: "مسح الرمز" })).toBeTruthy();
    fireEvent.click(screen.getByRole("button", { name: "رجوع" }));
    expect(screen.getByRole("button", { name: "مسح رمز المحل" })).toBeTruthy();
  });
});
