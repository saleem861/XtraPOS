import { cleanup, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { closeCustomerDisplay, customerDisplayChannel } from "../customerDisplay/customerDisplay";
import { CustomerDisplayPage } from "./CustomerDisplayPage";

describe("customer display page", () => {
  afterEach(() => cleanup());

  it("follows the sale sent by the POS window", async () => {
    render(<CustomerDisplayPage />);
    expect(screen.getByText("أهلًا وسهلًا")).toBeTruthy();
    const pos = new BroadcastChannel(customerDisplayChannel);
    pos.postMessage({ type: "state", state: {
      phase: "sale", business: "Smoker World", branch: "Labtop", customerName: "test5000",
      lines: [{ id: "1", name: "ولاعة غاز", quantity: "2", unitPrice: "6.00", lineTotal: "12.00" }],
      lastLineId: "1", pieces: "2", beforeDiscount: "12.00", discount: "0.00", total: "12.00",
    } });
    expect(await screen.findByText("أهلًا test5000")).toBeTruthy();
    expect(screen.getAllByText("ولاعة غاز").length).toBe(2);
    expect(screen.getByText("المطلوب")).toBeTruthy();
    expect(screen.queryByText("الخصم")).toBeNull();
    pos.postMessage({ type: "state", state: { phase: "payment", business: "", branch: "", customerName: null, total: "12.00", paid: "20.00", change: "8.00", method: "Cash" } });
    expect(await screen.findByText("الباقي لك")).toBeTruthy();
    expect(screen.getByText("8.00")).toBeTruthy();
    pos.close();
  });

  it("closes itself when the login screen starts an app update", async () => {
    const close = vi.spyOn(window, "close").mockImplementation(() => undefined);
    render(<CustomerDisplayPage />);
    closeCustomerDisplay();
    await waitFor(() => expect(close).toHaveBeenCalledTimes(1));
    close.mockRestore();
  });

  it("shows the link code with a moving pointer and keeps the internet code", async () => {
    render(<CustomerDisplayPage />);
    const pos = new BroadcastChannel(customerDisplayChannel);
    pos.postMessage({ type: "wifi", qr: "data:image/png;base64,wifi", ssid: "Shop-Guest" });
    pos.postMessage({ type: "member", qr: "data:image/png;base64,member", card: "data:image/png;base64,card", link: true });
    const offer = await screen.findByRole("dialog", { name: "ربط العضوية" });
    expect(offer.querySelector('img[alt="رمز ربط العضوية"]')).toBeTruthy();
    expect(offer.querySelectorAll(".cd-link-arrow").length).toBe(2);
    // رمز الإنترنت يبقى ظاهراً فوق عرض الربط.
    expect(offer.querySelector('img[alt="رمز الاتصال بالإنترنت"]')).toBeTruthy();
    expect(offer.textContent).toContain("Shop-Guest");
    pos.close();
  });

  it("always shows one membership card code with the internet code, and a success mark once verified", async () => {
    render(<CustomerDisplayPage />);
    const pos = new BroadcastChannel(customerDisplayChannel);
    pos.postMessage({ type: "wifi", qr: "data:image/png;base64,wifi", ssid: "Shop-Guest" });
    pos.postMessage({ type: "member", qr: "data:image/png;base64,member", card: "data:image/png;base64,card", link: false, verified: false });
    expect(await screen.findByText("امسح الرمز وابصم لفتح بطاقتك")).toBeTruthy();
    // رمز واحد للعضوية (البطاقة)، لا رمز ثانٍ لحساب Google/Apple، ومعه رمز الإنترنت.
    expect(screen.getAllByRole("img", { name: "رمز بطاقة العضوية" }).length).toBe(1);
    expect(screen.getByRole("img", { name: "رمز الاتصال بالإنترنت" })).toBeTruthy();
    pos.postMessage({ type: "member", qr: "data:image/png;base64,member", card: "data:image/png;base64,card", link: false, verified: true });
    expect(await screen.findByText("تم التحقق ✓")).toBeTruthy();
    pos.close();
  });

  it("fills the screen with the WhatsApp code of a customer being added or edited until it is cleared", async () => {
    render(<CustomerDisplayPage />);
    const pos = new BroadcastChannel(customerDisplayChannel);
    pos.postMessage({ type: "verify", qr: "data:image/png;base64,verify" });
    const dialog = await screen.findByRole("dialog", { name: "التحقق بالواتساب" });
    expect(dialog.querySelector("img")?.getAttribute("src")).toBe("data:image/png;base64,verify");
    pos.postMessage({ type: "verify", qr: "" });
    await waitFor(() => expect(screen.queryByRole("dialog", { name: "التحقق بالواتساب" })).toBeNull());
    pos.close();
  });

  it("shows a big short welcome when the customer's WhatsApp message arrives, then hides it", async () => {
    render(<CustomerDisplayPage />);
    const pos = new BroadcastChannel(customerDisplayChannel);
    pos.postMessage({ type: "welcome", name: "" });
    const welcome = await screen.findByRole("status", { name: "ترحيب بالزبون" });
    expect(welcome.textContent).toContain("أهلًا وسهلًا");
    pos.postMessage({ type: "welcome", name: "أحمد" });
    expect(await screen.findByText("أحمد")).toBeTruthy();
    await waitFor(() => expect(screen.queryByRole("status", { name: "ترحيب بالزبون" })).toBeNull(), { timeout: 4000 });
    pos.close();
  });
});
